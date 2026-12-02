# -----------------------------------------------------------------------------
# PyMCU CLI Driver -- `pymcu install` / `uninstall` / `libraries` / `search`
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
#
# -----------------------------------------------------------------------------
# SAFETY WARNING / HIGH RISK ACTIVITIES:
# THE SOFTWARE IS NOT DESIGNED, MANUFACTURED, OR INTENDED FOR USE IN HAZARDOUS
# ENVIRONMENTS REQUIRING FAIL-SAFE PERFORMANCE, SUCH AS IN THE OPERATION OF
# NUCLEAR FACILITIES, AIRCRAFT NAVIGATION OR COMMUNICATION SYSTEMS, AIR
# TRAFFIC CONTROL, DIRECT LIFE SUPPORT MACHINES, OR WEAPONS SYSTEMS.
# -----------------------------------------------------------------------------

"""
Library management for the current project.

PyPI carries the bytes; a curated index decides what exists.  PyPI is full of
Python that cannot compile for a microcontroller, and an install that "works"
and then breaks the build is worse than one that refuses -- so `pymcu install`
resolves names against the index at pymcu.org first, checks the target before
downloading anything, and only then hands the work to the project's package
manager.

Nothing is ever installed globally: a library the compiler cannot see in the
project's .venv might as well not exist.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, field
from importlib.metadata import PackageNotFoundError, version as dist_version
from pathlib import Path
from typing import Optional

import tomlkit
import typer
from packaging.requirements import InvalidRequirement, Requirement
from packaging.utils import canonicalize_name
from rich.console import Console
from rich.table import Table

from ..core import libraries as core_libraries
from ..core.boards import extension_board_chips, local_board, resolve_chip_for_board
from ..core.libraries import (
    LANGUAGE_LEVEL,
    Library,
    PROJECT_ENVIRONMENT_OVERRIDE,
    check_compatibility,
    chip_arch,
    discover_libraries,
    find_module_collisions,
    project_environment,
    site_packages_of,
    ssl_context,
    venv_bin_dir,
    venv_python,
)
from ..core.upstream_libraries import find_distribution, installed_distribution_version

console = Console()

DEFAULT_INDEX_URL = "https://libraries.pymcu.org/index.json"

# Mirror on raw.githubusercontent, tried when the primary does not answer.
# This is not belt-and-braces: the pymcu.org zone runs Bot Fight Mode, which
# answers 403 to requests from data centres -- and `pymcu install` runs inside
# other people's CI. An index that only resolves from a laptop would break
# reproducible builds for everyone else.
MIRROR_INDEX_URL = (
    "https://raw.githubusercontent.com/PyMCU/pymcu-libraries/main/index.json"
)
# Same file the build reads from (core.libraries.library_index_cache_file):
# an upstream library only reaches the compiler's include path once this
# command has fetched the index it is listed in.
CACHE_DIR = core_libraries.LIBRARY_INDEX_CACHE_DIR
CACHE_FILE = core_libraries.LIBRARY_INDEX_CACHE_FILE
DISTRIBUTION_PREFIX = "pymcu-lib-"
INDEX_CACHE_MAX_AGE_SECONDS = 24 * 60 * 60


# ---------------------------------------------------------------------------
# Index
# ---------------------------------------------------------------------------

def _index_urls() -> list[str]:
    """The URLs to try, in order. PYMCU_LIBRARY_INDEX overrides both."""
    override = os.environ.get("PYMCU_LIBRARY_INDEX")
    if override:
        return [override]
    return [DEFAULT_INDEX_URL, MIRROR_INDEX_URL]


def _index_url() -> str:
    return _index_urls()[0]


def _cache_file() -> Path:
    """
    The cache belongs to the source it came from.

    One file for everything meant that pointing PYMCU_LIBRARY_INDEX at another
    index -- a local file while testing, a fork, a staging copy -- kept serving
    whatever the default index had cached, with no way to tell from the output.
    The default source keeps the plain name so existing caches still count.
    Reads the module-level CACHE_FILE/CACHE_DIR, not core.libraries directly,
    so tests can isolate this from the real home directory by monkeypatching
    them; both default to the exact same path the build reads at
    core.libraries.library_index_cache_file().
    """
    override = os.environ.get("PYMCU_LIBRARY_INDEX")
    if not override:
        return CACHE_FILE

    digest = hashlib.sha256(override.encode("utf-8")).hexdigest()[:12]
    return CACHE_FILE.with_name(f"libraries-index-{digest}.json")


def _read_cached_index() -> dict | None:
    try:
        return json.loads(_cache_file().read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return None


def _cache_is_fresh() -> bool:
    try:
        age = time.time() - _cache_file().stat().st_mtime
    except OSError:
        return False
    return age <= INDEX_CACHE_MAX_AGE_SECONDS


# Why the last attempt failed, for the caller to show. A module-level value
# rather than a return value so the existing (index, source) contract stays put:
# every command asks for it in the one place it reports the failure.
_LAST_INDEX_ERROR = ""
_LAST_INDEX_SOURCE = ""


def last_index_error() -> str:
    """A human-readable reason the index could not be fetched, or ""."""
    return _LAST_INDEX_ERROR


def last_index_source() -> str:
    """Where the last index came from: network, cache, stale-cache, or ""."""
    return _LAST_INDEX_SOURCE


# Shared with the index builder, which fetches sdists over the same HTTPS and
# hits the same macOS trust-store problem.
_ssl_context = ssl_context


def _download_index(url: str) -> dict | None:
    global _LAST_INDEX_ERROR
    try:
        with urllib.request.urlopen(url, timeout=10) as response:
            return json.loads(response.read().decode("utf-8"))
    except urllib.error.URLError as exc:
        reason = getattr(exc, "reason", exc)
        if "CERTIFICATE_VERIFY_FAILED" in str(reason):
            context = _ssl_context()
            if context is not None:
                try:
                    with urllib.request.urlopen(url, timeout=10, context=context) as response:
                        return json.loads(response.read().decode("utf-8"))
                except Exception as retry_exc:
                    reason = retry_exc
            if "CERTIFICATE_VERIFY_FAILED" in str(reason):
                _LAST_INDEX_ERROR = (
                    "TLS certificate verification failed. This is a local trust "
                    "store problem, not the index being down: on a python.org "
                    "build for macOS, run "
                    "'/Applications/Python 3.x/Install Certificates.command', or "
                    "install certifi in this environment."
                )
                return None
        _LAST_INDEX_ERROR = f"{url}: {reason}"
        return None
    except (TimeoutError, json.JSONDecodeError, OSError, ValueError) as exc:
        _LAST_INDEX_ERROR = f"{url}: {exc}"
        return None


def fetch_index(refresh: bool = False) -> tuple[dict, str]:
    """
    Return (index, source), with source "network", "cache", "stale-cache" or "".

    A network failure is never fatal on its own: a cached index is worth far
    more than an aborted command, and the caller says where the data came from
    so a stale answer is never passed off as a fresh one.
    """
    global _LAST_INDEX_ERROR, _LAST_INDEX_SOURCE
    _LAST_INDEX_ERROR = ""
    _LAST_INDEX_SOURCE = ""

    cached = _read_cached_index()
    cache_is_fresh = cached is not None and _cache_is_fresh()
    if not refresh and cache_is_fresh:
        _LAST_INDEX_SOURCE = "cache"
        return cached, "cache"

    for url in _index_urls():
        payload = _download_index(url)
        if payload is None:
            continue
        _LAST_INDEX_ERROR = ""
        try:
            CACHE_DIR.mkdir(parents=True, exist_ok=True)
            _cache_file().write_text(json.dumps(payload), encoding="utf-8")
        except OSError:
            pass
        _LAST_INDEX_SOURCE = "network"
        return payload, "network"

    fallback = cached if cached is not None else _read_cached_index()
    if fallback is not None:
        source = "cache" if _cache_is_fresh() else "stale-cache"
        _LAST_INDEX_SOURCE = source
        return fallback, source
    return {}, ""


def _entries(index: dict) -> list[dict]:
    entries = index.get("libraries", []) if isinstance(index, dict) else []
    return [e for e in entries if isinstance(e, dict)]


def find_entry(index: dict, name: str) -> dict | None:
    """Look a library up by its short name or by its distribution name."""
    wanted = name.strip().lower()
    for entry in _entries(index):
        if wanted in (str(entry.get("name", "")).lower(),
                      str(entry.get("distribution", "")).lower()):
            return entry
    return None


def entry_verdict(entry: dict, chip: str, flavors: list[str]) -> list[str]:
    """Reasons an index entry cannot serve this target, from measured data."""
    reasons: list[str] = []
    arch = chip_arch(chip)

    status = str(entry.get("status", "active"))
    if status == "broken":
        reasons.append("the index reports it no longer builds with the current compiler")

    measured = entry.get("measured", {}).get("targets", {})
    if isinstance(measured, dict) and chip.lower() in measured:
        result = measured[chip.lower()]
        build = str(result.get("build", "")) if isinstance(result, dict) else str(result)
        if build and build != "ok":
            reasons.append(f"measured as '{build}' on {chip}")
    else:
        declared_arch = [str(a).lower() for a in entry.get("arch", [])]
        if declared_arch and arch and arch not in declared_arch:
            reasons.append(
                f"supports {', '.join(declared_arch)}; this project targets {chip} ({arch})"
            )

    layer = str(entry.get("layer", "native"))
    if layer != "native" and layer not in flavors:
        declared = ", ".join(flavors) if flavors else "none"
        reasons.append(
            f"is written against the {layer} layer, but this project declares "
            f"stdlib = [{declared}]"
        )

    level = int(entry.get("requires", {}).get("language_level", 1))
    if level > LANGUAGE_LEVEL:
        reasons.append(f"needs language level {level}; this driver provides {LANGUAGE_LEVEL}")

    return reasons


# ---------------------------------------------------------------------------
# JSON shaping (consumed by the IDE plugins; keep the keys stable)
# ---------------------------------------------------------------------------

def measured_for(entry: dict, chip: str) -> dict:
    """
    What compiling this library's example produced, on *chip* and everywhere else.

    The flash figure is the whole point of a library page on a part with 32 KB
    of it, and it is the one number nobody has to take on trust: it comes from a
    build, not from a claim.
    """
    targets = entry.get("measured", {}).get("targets", {})
    if not isinstance(targets, dict):
        targets = {}

    here = targets.get(chip.lower()) if chip else None
    return {
        "targets": {
            str(name): {
                "build": str(result.get("build", "")) if isinstance(result, dict) else str(result),
                "flash": (result.get("flash") if isinstance(result, dict) else None),
                "ram": (result.get("ram") if isinstance(result, dict) else None),
            }
            for name, result in sorted(targets.items())
        },
        "flash": here.get("flash") if isinstance(here, dict) else None,
        "ram": here.get("ram") if isinstance(here, dict) else None,
        "compiler": str(entry.get("measured", {}).get("compiler", "")),
        "date": str(entry.get("measured", {}).get("date", "")),
    }


def _entry_json(entry: dict, reasons: list[str], installed: set[str],
                chip: str = "") -> dict:
    """An index entry as the IDE plugins consume it."""
    distribution = str(entry.get("distribution", ""))
    return {
        "name": str(entry.get("name", "")),
        "distribution": distribution,
        "version": str(entry.get("version", "")),
        "summary": str(entry.get("summary", "")),
        "categories": [str(c) for c in entry.get("categories", [])],
        "layer": str(entry.get("layer", "native")),
        "adapters": [str(a) for a in entry.get("adapters", [])],
        "arch": [str(a) for a in entry.get("arch", [])],
        "provides": [str(m) for m in entry.get("provides", [])],
        "status": str(entry.get("status", "active")),
        "repository": str(entry.get("repository", "")),
        "measured": measured_for(entry, chip),
        "readme": str(entry.get("readme", "")),
        "readme_type": str(entry.get("readme_type", "")),
        "example": entry.get("example") or {},
        # Empty means "nothing stops this library serving the current target".
        "reasons": reasons,
        "fits": not reasons,
        "installed": distribution.lower() in installed,
    }


def _installed_json(lib: Library, project: Project) -> dict:
    """An installed library as the IDE plugins consume it."""
    reasons = (check_compatibility(lib, chip=project.chip, flavors=project.flavors)
               if project.chip else ["no board or target declared"])
    return {
        "kind": "library",
        "name": lib.name,
        "distribution": lib.distribution,
        "version": lib.version,
        "summary": lib.summary,
        "modules": list(lib.modules),
        "categories": list(lib.categories),
        "layer": lib.layer,
        # The manifest knows both of these; leaving them out made an installed
        # library look poorer than the same library in the registry listing.
        "adapters": list(lib.adapters),
        "arch": list(lib.arch),
        "chips": list(lib.chips),
        "repository": lib.repository,
        "license": lib.license,
        "reasons": reasons,
        "usable": not reasons,
    }


# ---------------------------------------------------------------------------
# Project context
# ---------------------------------------------------------------------------

class Project:
    """The project in the current directory: its config, chip and environment."""

    def __init__(self, path: Path, doc: tomlkit.TOMLDocument):
        self.path = path
        self.root = path.parent
        self.doc = doc
        cfg = doc.get("tool", {}).get("pymcu", {})
        self.flavors = [str(f) for f in cfg.get("stdlib", [])]
        board = cfg.get("board")
        target = cfg.get("target") or cfg.get("chip")
        if board:
            self.chip = local_board(self.root, str(board)).get("chip") or resolve_chip_for_board(
                str(board), extension_board_chips(self.flavors)) or ""
        else:
            self.chip = str(target) if target else ""
        self.board = str(board) if board else ""

    @property
    def venv(self) -> Path:
        return self.root / ".venv"


def _installed_libraries(project: Project) -> tuple[list[Library], list[str]]:
    """
    The libraries visible to a build of this project.

    Read from the project's own .venv whenever it exists: the driver may be
    running from somewhere else entirely (pipx, a global install, or simply the
    moment right after installing into that .venv), and what matters is what the
    compiler will find, not what this interpreter happens to import.
    """
    import importlib

    importlib.invalidate_caches()
    environment = project_environment(project.root)
    if environment is not None:
        search = site_packages_of(environment)
        if search:
            return discover_libraries(search_path=search)
    return discover_libraries()


def _load_project() -> Project:
    path = Path("pyproject.toml")
    if not path.exists():
        console.print("[red]No pyproject.toml found. Are you in a pymcu project?[/red]")
        raise typer.Exit(code=1)
    return Project(path, tomlkit.loads(path.read_text(encoding="utf-8")))


def _require_chip(project: Project) -> str:
    if not project.chip:
        console.print(
            "[red]This project declares no board or target in \\[tool.pymcu].[/red]\n"
            "[dim]A library is only installable once we know which chip it has to serve.[/dim]"
        )
        raise typer.Exit(code=1)
    return project.chip


# ---------------------------------------------------------------------------
# Package manager plumbing
# ---------------------------------------------------------------------------

def _uv_bin() -> str | None:
    found = shutil.which("uv")
    if found:
        return found
    candidate = Path(sys.executable).parent / ("uv.exe" if sys.platform == "win32" else "uv")
    return str(candidate) if candidate.is_file() else None


def _poetry_bin() -> str | None:
    return shutil.which("poetry")


def _venv_python(project: Project) -> Path:
    return venv_python(project.venv)


def _project_package_manager(project: Project) -> str:
    """Return the manager that owns this project's dependency graph."""
    if (project.root / "uv.lock").exists():
        return "uv"
    if (project.root / "poetry.lock").exists():
        return "poetry"
    # Poetry 2 uses [project] for dependencies. The [tool.poetry] table is
    # still its ownership marker before the first lock is created, and it also
    # covers Poetry 1 projects whose dependencies live below that table.
    if "poetry" in project.doc.get("tool", {}):
        return "poetry"
    return "pip"


def _manager_records_dependencies(project: Project) -> bool:
    return _project_package_manager(project) in ("uv", "poetry")


def _uses_uv_add(project: Project) -> bool:
    """Compatibility helper for callers that need uv's recording behavior."""
    return _project_package_manager(project) == "uv" and _uv_bin() is not None


def install_command(project: Project, distribution: str, *, pre: bool) -> list[str] | None:
    """The command that installs *distribution* into this project's environment."""
    manager = _project_package_manager(project)
    if manager == "uv":
        uv = _uv_bin()
        if uv is None:
            return None
        return [uv, "add", distribution] + (["--prerelease=allow"] if pre else [])
    if manager == "poetry":
        poetry = _poetry_bin()
        if poetry is None:
            return None
        return [poetry, "add", distribution] + (["--allow-prereleases"] if pre else [])

    python = _venv_python(project)
    if not python.exists():
        return None
    return [str(python), "-m", "pip", "install", distribution] + (["--pre"] if pre else [])


def uninstall_command(project: Project, distribution: str) -> list[str] | None:
    """The command that removes *distribution* from this project's environment."""
    manager = _project_package_manager(project)
    if manager == "uv":
        uv = _uv_bin()
        if uv is None:
            return None
        return [uv, "remove", distribution]
    if manager == "poetry":
        poetry = _poetry_bin()
        if poetry is None:
            return None
        return [poetry, "remove", distribution]

    python = _venv_python(project)
    if not python.exists():
        return None
    return [str(python), "-m", "pip", "uninstall", "-y", distribution]


def _needs_environment(project: Project) -> bool:
    """True when the project has no environment and nothing here would create one."""
    if project.venv.exists():
        return False
    manager = _project_package_manager(project)
    if manager == "uv":
        return _uv_bin() is None
    if manager == "poetry":
        return _poetry_bin() is None
    return True


def _run(cmd: list[str], cwd: Path) -> bool:
    result = subprocess.run(cmd, cwd=cwd)
    return result.returncode == 0


# ---------------------------------------------------------------------------
# pyproject.toml editing
# ---------------------------------------------------------------------------

_INLINE_REQUIREMENT_COMMENT = re.compile(r"(?P<body>.*?)(?P<comment>\s+#.*)$")
_REQUIREMENT_HASHES = re.compile(r"\s+--hash(?:=|\s+).*$")
_REQUIRE_HASHES_OPTION = re.compile(r"^\s*--require-hashes\b")
_HASH_OPTION = re.compile(r"\s--hash(?:=|\s+)")


class HashLockedRequirementError(Exception):
    """A requirements.txt dependency is hash-locked and cannot be rewritten."""


def _requirement_parts(value: str) -> tuple[str, str]:
    """The PEP 508 portion and inline comment of a requirements.txt line."""
    match = _INLINE_REQUIREMENT_COMMENT.match(value)
    body = match.group("body") if match else value
    comment = match.group("comment") if match else ""
    return _REQUIREMENT_HASHES.sub("", body).strip(), comment


def _requirement_name(value: str) -> str | None:
    """Return the normalized project name from one PEP 508 requirement."""
    requirement, _ = _requirement_parts(value)
    if not requirement or requirement.startswith(("-", "#")):
        return None
    try:
        return str(canonicalize_name(Requirement(requirement).name))
    except InvalidRequirement:
        return None


def _requirement_blocks(lines: list[str]) -> list[list[str]]:
    """Group physical requirements.txt lines joined by trailing backslashes."""
    blocks: list[list[str]] = []
    current: list[str] = []
    for line in lines:
        current.append(line)
        if line.rstrip().endswith("\\"):
            continue
        blocks.append(current)
        current = []
    if current:
        blocks.append(current)
    return blocks


def _requirement_block_value(block: list[str]) -> str:
    """One logical requirement suitable for PEP 508 name parsing."""
    parts: list[str] = []
    for line in block:
        part = line.strip()
        if part.endswith("\\"):
            part = part[:-1].rstrip()
        parts.append(part)
    return " ".join(parts)


def _requirement_block_is_hash_locked(lines: list[str], block: list[str]) -> bool:
    """
    Whether *block* must keep its exact hash: either the whole file requires
    one (`--require-hashes`), or this particular requirement already carries
    one. `pip install --require-hashes` refuses to run at all if any
    requirement in the file is missing a hash, so overwriting either case
    with a plain unhashed line breaks the very next `pip install -r
    requirements.txt`.
    """
    if any(_REQUIRE_HASHES_OPTION.match(line) for line in lines):
        return True
    return any(_HASH_OPTION.search(line) for line in block)


def _add_dependency(project: Project, requirement: str) -> None:
    """
    Record the dependency, preserving the file's existing formatting.

    Raises HashLockedRequirementError instead of touching a hash-locked
    block whose pinned version does not already match -- there is no hash
    to compute here, and writing an unhashed line in its place would leave
    `--require-hashes` to fail on the very next install.
    """
    doc = project.doc
    req_file = project.root / "requirements.txt"
    if req_file.exists():
        lines = req_file.read_text(encoding="utf-8").splitlines()
        name = _requirement_name(requirement)
        new_value, _ = _requirement_parts(requirement)
        updated: list[str] = []
        replaced = False
        for block in _requirement_blocks(lines):
            value = _requirement_block_value(block)
            if _requirement_name(value) != name:
                updated.extend(block)
                continue
            if _requirement_block_is_hash_locked(lines, block):
                existing_value, _ = _requirement_parts(value)
                if existing_value != new_value:
                    raise HashLockedRequirementError(
                        f"{name}: requirements.txt pins this dependency with "
                        "--hash, and the version to record does not match "
                        f"what is already pinned ({existing_value!r} vs "
                        f"{new_value!r}). Regenerate the hashes for the new "
                        "version and update requirements.txt by hand."
                    )
                # Already exactly what we would have recorded; the existing
                # hash is still valid for it, so the block is left alone.
                updated.extend(block)
                replaced = True
                continue
            if not replaced:
                _, comment = _requirement_parts(value)
                updated.append(requirement + comment)
                replaced = True
        lines = updated
        if not replaced:
            lines.append(requirement)
        req_file.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return
    if "project" not in doc:
        console.print(
            "[yellow]No \\[project] table and no requirements.txt: the library is "
            "installed but not recorded as a dependency.[/yellow]"
        )
        return

    deps = doc["project"].get("dependencies")
    if deps is None:
        deps = tomlkit.array()
        doc["project"]["dependencies"] = deps

    name = _requirement_name(requirement)
    for existing in list(deps):
        if _requirement_name(str(existing)) == name:
            deps.remove(existing)
    deps.append(requirement)
    project.path.write_text(tomlkit.dumps(doc), encoding="utf-8")


def _remove_dependency(project: Project, distribution: str) -> None:
    name = str(canonicalize_name(distribution))
    req_file = project.root / "requirements.txt"
    if req_file.exists():
        lines = req_file.read_text(encoding="utf-8").splitlines()
        lines = [
            line
            for block in _requirement_blocks(lines)
            if _requirement_name(_requirement_block_value(block)) != name
            for line in block
        ]
        req_file.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return
    doc = project.doc
    deps = doc.get("project", {}).get("dependencies")
    if deps is None:
        return
    for existing in list(deps):
        if _requirement_name(str(existing)) == name:
            deps.remove(existing)
    project.path.write_text(tomlkit.dumps(doc), encoding="utf-8")


# Every file a package manager's add/remove command, or our own
# _add_dependency/_remove_dependency, might touch while recording a
# dependency. Rollback needs all of them: uv and Poetry rewrite the lock
# alongside pyproject.toml in the same `add`.
_DEPENDENCY_STATE_FILES = ("pyproject.toml", "uv.lock", "poetry.lock", "requirements.txt")


def _snapshot_dependency_state(project: Project) -> dict[str, bytes | None]:
    """Byte-for-byte contents of every dependency file that exists, taken
    before an install command is run so a failed install can be undone."""
    return {
        name: (project.root / name).read_bytes()
        if (project.root / name).is_file() else None
        for name in _DEPENDENCY_STATE_FILES
    }


def _restore_dependency_state(project: Project, snapshot: dict[str, bytes | None]) -> None:
    """Put every dependency file back exactly as *snapshot* found it."""
    for name, content in snapshot.items():
        path = project.root / name
        if content is None:
            path.unlink(missing_ok=True)
        else:
            path.write_bytes(content)


def _dependency_already_declared(project: Project, distribution: str) -> bool:
    """
    Whether *distribution* was already a recorded dependency on disk.

    Read fresh from the files themselves, not from `project.doc` (which may
    already be stale by the time a rollback runs): a caller checks this
    before the install command -- `uv add`, `poetry add`, or our own
    _add_dependency -- ever touches them, so a later rollback knows whether
    removing the dependency would delete something this command introduced
    or something that predates it.
    """
    name = str(canonicalize_name(distribution))

    req_file = project.root / "requirements.txt"
    if req_file.is_file():
        lines = req_file.read_text(encoding="utf-8").splitlines()
        return any(
            _requirement_name(_requirement_block_value(block)) == name
            for block in _requirement_blocks(lines)
        )

    try:
        doc = tomlkit.loads(project.path.read_text(encoding="utf-8"))
    except (OSError, tomlkit.exceptions.ParseError):
        return False

    deps = doc.get("project", {}).get("dependencies") or []
    if any(_requirement_name(str(existing)) == name for existing in deps):
        return True

    poetry_deps = doc.get("tool", {}).get("poetry", {}).get("dependencies", {})
    if isinstance(poetry_deps, dict):
        return any(str(canonicalize_name(str(key))) == name for key in poetry_deps)
    return False


# ---------------------------------------------------------------------------
# Verification build
# ---------------------------------------------------------------------------

def _pymcu_executable() -> Path | None:
    candidate = Path(sys.executable).parent / ("pymcu.exe" if sys.platform == "win32" else "pymcu")
    if candidate.exists():
        return candidate
    found = shutil.which("pymcu")
    return Path(found) if found else None


def _verification_pymcu(project: Project) -> Path | None:
    """The PyMCU command running inside the project's own environment."""
    environment = project_environment(project.root)
    if environment is not None:
        bin_dir = venv_bin_dir(environment)
        name = "pymcu.exe" if bin_dir.name == "Scripts" else "pymcu"
        candidate = bin_dir / name
        if candidate.is_file():
            return candidate
    return _pymcu_executable()


def verify_imports(lib: Library, project: Project) -> tuple[bool, str]:
    """
    Compile a program that imports what the library says it provides.

    This used to build the library's example, which meant every wheel had to
    carry one -- examples are a repository and sdist thing, like tests, and
    putting them in the package is what let them leak onto the include path.
    Importing the declared modules asks a narrower question and a more
    honest one: do the modules this library promises resolve, and does their
    code compile, for *this* project's chip and layer. The full per-chip
    measurement is the index's job, where the sdist is at hand.
    """
    modules = [m for m in lib.modules if not m.startswith("_")]
    return _verify_module_imports(modules, project)


def verify_upstream_imports(entry: dict, project: Project) -> tuple[bool, str]:
    """
    The same check as verify_imports(), for an upstream entry.

    There is no Library object to read `modules` off: an upstream
    distribution ships no manifest, so what it provides comes from the index
    entry itself instead.
    """
    modules = [str(m) for m in entry.get("provides", [])]
    return _verify_module_imports(modules, project)


def _verify_module_imports(modules: list[str], project: Project) -> tuple[bool, str]:
    if not modules:
        return True, "nothing public to verify"

    pymcu = _verification_pymcu(project)
    if pymcu is None:
        return True, "pymcu executable not found -- skipped"
    environment = project_environment(project.root)
    if environment is not None and not site_packages_of(environment):
        return True, "project environment site-packages not found -- verification skipped"

    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp) / "verify"
        (work / "src").mkdir(parents=True)

        doc = tomlkit.document()
        project_table = tomlkit.table()
        project_table["name"] = "pymcu-import-check"
        project_table["version"] = "0.0.0"
        project_table["dependencies"] = tomlkit.array()
        doc["project"] = project_table

        pymcu_cfg = tomlkit.table()
        pymcu_cfg["target"] = project.chip
        pymcu_cfg["sources"] = "src"
        pymcu_cfg["entry"] = "main.py"
        if project.flavors:
            arr = tomlkit.array()
            for flavor in project.flavors:
                arr.append(flavor)
            pymcu_cfg["stdlib"] = arr
        tool = tomlkit.table()
        tool["pymcu"] = pymcu_cfg
        doc["tool"] = tool
        (work / "pyproject.toml").write_text(tomlkit.dumps(doc), encoding="utf-8")

        # Importing a module is enough to compile it: the frontend reads the
        # whole file. Nothing is called, so this stays valid whatever the
        # library's API looks like.
        imports = "\n".join(f"import {module}" for module in modules)
        (work / "src" / "main.py").write_text(
            f"{imports}\n\n\ndef main():\n    while True:\n        pass\n",
            encoding="utf-8",
        )

        process_environment = os.environ.copy()
        if environment is not None:
            process_environment[PROJECT_ENVIRONMENT_OVERRIDE] = str(environment)
        result = subprocess.run(
            [str(pymcu), "build"], cwd=work, capture_output=True, text=True,
            env=process_environment,
        )
        if result.returncode == 0:
            listed = ", ".join(modules)
            return True, f"{listed} compiles for this chip"

        detail = (result.stderr or result.stdout or "").strip().splitlines()
        return False, detail[-1] if detail else "build failed"


# ---------------------------------------------------------------------------
# Commands
# ---------------------------------------------------------------------------

@dataclass
class ChangeResult:
    """The outcome of an install or an uninstall, for whoever asked for it."""

    ok: bool
    message: str
    log: list[str] = field(default_factory=list)
    library: Library | None = None
    entry: dict | None = None

    def failed(self, message: str) -> "ChangeResult":
        self.ok = False
        self.message = message
        return self


def resolve_from_index(project: Project, name: str, *, refresh: bool = False
                       ) -> tuple[dict | None, str, str]:
    """
    Look *name* up in the index and decide whether it can serve this project.

    Returns (entry, distribution, error). A non-empty error means no, and says
    why in the words the user needs to act on.
    """
    fetched, source = fetch_index(refresh=refresh)
    entry = find_entry(fetched, name)
    if entry is None:
        if not fetched:
            detail = f" {last_index_error()}" if last_index_error() else ""
            return None, "", (
                f"Could not reach the library index at {_index_url()} and no cached copy "
                f"is available.{detail}"
            )
        if source == "stale-cache":
            cache_hint = (
                " This answer came from a stale cached index because its automatic "
                "refresh failed; retry with --refresh when network access is available."
            )
        elif source == "cache":
            cache_hint = (
                " This answer came from the cached index; retry with --refresh to "
                "check for updates."
            )
        else:
            cache_hint = ""
        return None, "", (
            f"'{name}' is not in the PyMCU library index. PyMCU only installs libraries "
            "that are known to compile; to add one, open a PR against the "
            f"pymcu-libraries repository.{cache_hint}"
        )

    reasons = entry_verdict(entry, project.chip, project.flavors)
    if reasons:
        return entry, "", (
            f"'{name}' does not fit this project: "
            + "; ".join(f"it {reason}" for reason in reasons)
        )

    distribution = str(entry.get("distribution") or f"{DISTRIBUTION_PREFIX}{name}")
    return entry, distribution, ""


def _finish_upstream_install(project: Project, entry: dict, distribution: str, *,
                             verify: bool, result: ChangeResult,
                             snapshot: dict[str, bytes | None] | None = None,
                             pre_existing: bool = False) -> ChangeResult:
    """
    Finish installing an upstream distribution.

    There is no pymcu.toml and no pymcu.libraries entry point to find it by,
    so the preflight a manifest library goes through below does not apply:
    this only confirms a distribution by this name actually landed in the
    project's environment, then verifies its declared modules the same way.

    *snapshot* and *pre_existing* describe the dependency state from before
    the install command ran (see install_library) and are only ever passed
    through to rollback().
    """
    environment = project_environment(project.root)
    search = site_packages_of(environment) if environment is not None else None
    expected_version = str(entry.get("version", ""))
    exact = find_distribution(distribution, search, version=expected_version)
    version = (
        exact.version or "unknown"
        if exact is not None
        else installed_distribution_version(distribution, search)
    )
    if version is None:
        return result.failed(rollback(
            project, distribution,
            "it did not install (nothing by that name is in the project's environment)",
            snapshot=snapshot, pre_existing=pre_existing,
        ))
    if version != expected_version:
        return result.failed(rollback(
            project, distribution,
            f"installed version {version}, but the library index measured "
            f"{expected_version}",
            snapshot=snapshot, pre_existing=pre_existing,
        ))

    if verify:
        ok, detail = verify_upstream_imports(entry, project)
        if not ok:
            return result.failed(rollback(
                project, distribution,
                f"it does not compile for {project.chip}: {detail}",
                snapshot=snapshot, pre_existing=pre_existing,
            ))
        result.log.append(f"Verified: {detail}")

    # uv and Poetry record it as part of their add command. Pip does not.
    if not _manager_records_dependencies(project):
        try:
            _add_dependency(project, f"{distribution}=={version}")
        except HashLockedRequirementError as exc:
            return result.failed(rollback(
                project, distribution, str(exc),
                snapshot=snapshot, pre_existing=pre_existing,
            ))

    result.entry = entry
    result.message = f"{entry.get('name') or distribution} {version} installed"
    return result


def install_library(project: Project, name: str, *, verify: bool = True,
                    from_pypi: bool = False, refresh: bool = False,
                    pre: bool = True) -> ChangeResult:
    """
    Install a library into *project*, with every check the CLI applies.

    The command and the local UI both go through here, so neither can grow a
    behaviour the other does not have -- which is how `pio home` and its CLI
    drifted apart.
    """
    result = ChangeResult(ok=True, message="")

    if not project.chip:
        return result.failed(
            "This project declares no board or target in [tool.pymcu]. A library is only "
            "installable once we know which chip it has to serve."
        )

    entry: dict | None = None
    distribution = name
    if not from_pypi:
        entry, distribution, error = resolve_from_index(project, name, refresh=refresh)
        if error:
            return result.failed(error)
        if last_index_source() == "stale-cache":
            result.log.append(
                "Using a cached library index older than 24 hours because its "
                "automatic refresh failed."
            )
        if str(entry.get("status", "active")) == "unmaintained":
            result.log.append("Note: the index marks this library as unmaintained.")

    if _needs_environment(project):
        manager = _project_package_manager(project)
        return result.failed(
            f"This {manager}-managed project has no usable environment. Install its "
            "dependencies first: a library the compiler cannot see in the project's "
            "environment does nothing."
        )

    install_requirement = distribution
    if entry is not None and str(entry.get("kind", "")) == "upstream":
        install_requirement = f"{distribution}=={entry['version']}"
    cmd = install_command(project, install_requirement, pre=pre)
    if cmd is None:
        manager = _project_package_manager(project)
        return result.failed(
            f"The package manager for this project is {manager}, but its executable or "
            "environment is not available."
        )

    known = {lib.name for lib in _installed_libraries(project)[0]}
    # Taken before the install command runs: `uv add` / `poetry add` rewrite
    # pyproject.toml and the lock file as part of installing, before this
    # code ever learns whether the package actually works. A rollback needs
    # both what to restore and whether *distribution* predates this command,
    # so it never deletes a dependency this command did not introduce.
    dependency_snapshot = _snapshot_dependency_state(project)
    dependency_pre_existing = _dependency_already_declared(project, distribution)
    result.log.append(f"Installing {install_requirement} ...")
    if not _run(cmd, project.root):
        return result.failed(f"Installation of {distribution} failed.")

    if entry is not None and str(entry.get("kind", "")) == "upstream":
        # No pymcu.toml, no pymcu.libraries entry point: there is no Library
        # to find on disk the way a manifest library's preflight below does,
        # so the check is simpler -- did a distribution by this name actually
        # land in the project's environment.
        return _finish_upstream_install(
            project, entry, distribution, verify=verify, result=result,
            snapshot=dependency_snapshot, pre_existing=dependency_pre_existing,
        )

    # Preflight against what actually landed on disk. The index can lag behind a
    # release; the manifest in the wheel cannot. The package is found through the
    # entry point it registered, never by guessing an import name from the
    # distribution name -- those differ by design, and a local path has neither.
    installed, problems_found = _installed_libraries(project)
    lib = next((candidate for candidate in installed if candidate.name not in known), None)
    if lib is None and entry is not None:
        lib = next((c for c in installed if c.name == str(entry.get("name", ""))), None)

    if lib is None:
        detail = "; ".join(problems_found) if problems_found else (
            "it registers no pymcu.libraries entry point, so the compiler would never see it"
        )
        return result.failed(rollback(
            project, distribution, detail,
            snapshot=dependency_snapshot, pre_existing=dependency_pre_existing,
        ))

    problems = check_compatibility(lib, chip=project.chip, flavors=project.flavors)
    problems.extend(
        collision for collision in find_module_collisions(installed)
        if lib.distribution in collision
    )
    if problems:
        return result.failed(rollback(
            project, lib.distribution, "; ".join(problems),
            snapshot=dependency_snapshot, pre_existing=dependency_pre_existing,
        ))

    if verify:
        ok, detail = verify_imports(lib, project)
        if not ok:
            return result.failed(rollback(
                project, lib.distribution,
                f"it does not compile for {project.chip}: {detail}",
                snapshot=dependency_snapshot, pre_existing=dependency_pre_existing,
            ))
        result.log.append(f"Verified: {detail}")

    # uv and Poetry record it as part of their add command. Pip does not.
    if not _manager_records_dependencies(project):
        try:
            _add_dependency(project, f"{distribution}>={lib.version}")
        except HashLockedRequirementError as exc:
            return result.failed(rollback(
                project, lib.distribution, str(exc),
                snapshot=dependency_snapshot, pre_existing=dependency_pre_existing,
            ))

    result.library = lib
    result.entry = entry
    result.message = f"{lib.name} {lib.version} installed"
    return result


def uninstall_library(project: Project, name: str) -> ChangeResult:
    """Remove a library from *project* and stop recording it as a dependency."""
    result = ChangeResult(ok=True, message="")

    libraries_installed, _ = _installed_libraries(project)
    match = next(
        (lib for lib in libraries_installed
         if name.lower() in (lib.name.lower(), lib.distribution.lower())),
        None,
    )
    distribution = match.distribution if match else name
    if match is None:
        entry = find_entry(core_libraries.read_cached_library_index(), name)
        if entry is not None and str(entry.get("kind", "")) == "upstream":
            distribution = str(entry.get("distribution") or name)

    cmd = uninstall_command(project, distribution)
    if cmd is None:
        return result.failed("No .venv in this project and uv is not available.")

    if not _run(cmd, project.root):
        return result.failed(f"Could not uninstall {distribution}.")

    if not _manager_records_dependencies(project):
        _remove_dependency(project, distribution)

    result.message = f"{distribution} removed"
    return result


def rollback(project: Project, distribution: str, reason: str, *,
            snapshot: dict[str, bytes | None] | None = None,
            pre_existing: bool = False) -> str:
    """
    Undo an install that turned out not to fit, and describe the outcome.

    `uv add` / `poetry add` record the dependency -- and re-lock -- before
    this code ever sees whether the package actually works, so the rollback
    has to undo that too. When *distribution* was already a declared
    dependency before this command ran (*pre_existing*), `uv remove` /
    `poetry remove` / `pip uninstall` would delete something this command
    never added; restoring *snapshot* (the dependency files exactly as they
    were before the install command ran) is the only safe undo then. A
    brand-new dependency has nothing to preserve, so the manager's own
    remove command still applies.
    """
    message = f"{distribution} cannot be used here: {reason}"

    if pre_existing:
        if snapshot is not None:
            _restore_dependency_state(project, snapshot)
            return (
                f"{message}. {distribution} was already a dependency before this "
                "command; restored its prior version and lock state instead of "
                "removing it."
            )
        return (
            f"{message}. {distribution} was already a dependency before this "
            "command; left in place rather than removed."
        )

    cmd = uninstall_command(project, distribution)
    if cmd is None:
        if snapshot is not None:
            _restore_dependency_state(project, snapshot)
        return f"{message}. Could not roll back automatically; remove it with: pip uninstall {distribution}"

    outcome = subprocess.run(cmd, cwd=project.root, capture_output=True, text=True)
    if outcome.returncode == 0:
        return f"{message}. Rolled back: it is not installed and not recorded."
    if snapshot is not None:
        _restore_dependency_state(project, snapshot)
    return f"{message}. Rollback failed; undo it with: {' '.join(cmd)}"


def install(
    name: str = typer.Argument(..., help="Library name as listed in the PyMCU index."),
    from_pypi: bool = typer.Option(
        False, "--from-pypi",
        help="Skip the index and install this distribution straight from PyPI. "
             "The manifest is still required.",
    ),
    verify: bool = typer.Option(
        True, "--verify/--no-verify",
        help="Compile the library's example for this project's chip after installing.",
    ),
    refresh: bool = typer.Option(False, "--refresh", help="Re-download the index first."),
    pre: bool = typer.Option(
        True, "--pre/--no-pre",
        help="Allow pre-release versions (default: on, PyMCU is in alpha).",
    ),
):
    """Install a PyMCU library into this project."""
    project = _load_project()

    result = install_library(project, name, verify=verify, from_pypi=from_pypi,
                             refresh=refresh, pre=pre)

    for note in result.log:
        console.print(f"[dim]{note}[/dim]")

    if not result.ok:
        console.print(f"[red]{result.message}[/red]")
        if "not in the PyMCU library index" in result.message:
            console.print(
                "[dim]To install it anyway: pymcu install --from-pypi <distribution>[/dim]")
        raise typer.Exit(code=1)

    lib = result.library
    console.print(f"[bold green]+[/bold green] {result.message}.")
    if lib is not None:
        console.print(f"  import with: [bold]from {lib.modules[0]} import ...[/bold]")
        for flavor in project.flavors:
            if lib.adapter_dir(flavor) is not None:
                console.print(f"  using the [bold]{flavor}[/bold] adapter")
    elif result.entry:
        # Upstream: no Library object, no adapters -- the index entry is all
        # there is, and it is exactly what it shipped from PyPI.
        provides = [str(m) for m in result.entry.get("provides", [])]
        if provides:
            console.print(f"  import with: [bold]from {provides[0]} import ...[/bold]")
        console.print("  [dim]upstream: unmodified, from PyPI[/dim]")
    if result.entry:
        _print_measured(result.entry, project.chip)


def _print_measured(entry: dict, chip: str) -> None:
    measured = entry.get("measured", {}).get("targets", {})
    result = measured.get(chip.lower()) if isinstance(measured, dict) else None
    if isinstance(result, dict) and result.get("flash") is not None:
        line = f"  measured on {chip}: [bold]{result['flash']}[/bold] bytes flash"
        # RAM is only mentioned when it was measured. The index does not
        # measure it yet, and "? bytes RAM" reads like a figure that went
        # missing rather than one nobody took.
        if result.get("ram") is not None:
            line += f", [bold]{result['ram']}[/bold] bytes RAM"
        console.print(line)


def uninstall(
    name: str = typer.Argument(..., help="Library name or distribution to remove."),
):
    """Remove a PyMCU library from this project."""
    project = _load_project()
    result = uninstall_library(project, name)

    if not result.ok:
        console.print(f"[red]{result.message}[/red]")
        raise typer.Exit(code=1)

    console.print(f"[bold green]-[/bold green] {result.message}.")


def _installed_upstream(project: Project) -> list:
    """
    Upstream distributions installed here, cross-referenced against the
    (cached) index -- the same source a build reads (core.upstream_libraries).
    A project that never ran `pymcu install`/`search` has no cache yet, so
    this is empty rather than wrong: there is no manifest inside the
    distribution itself to fall back to.
    """
    from ..core.upstream_libraries import discover_installed_upstream, upstream_entries

    index = core_libraries.read_cached_library_index()
    entries = upstream_entries(index)
    if not entries:
        return []
    environment = project_environment(project.root)
    search = site_packages_of(environment) if environment is not None else None
    return discover_installed_upstream(entries, search)


def _upstream_json(entry) -> dict:
    return {
        "kind": "upstream",
        "name": entry.name,
        "distribution": entry.distribution,
        "version": entry.version,
        "provides": list(entry.provides),
        "layer": entry.layer,
        "repository": entry.repository,
    }


def libraries(
    all_targets: bool = typer.Option(
        False, "--all", help="List every installed library, not just the usable ones."),
    json_output: bool = typer.Option(
        False, "--json", help="Emit the list as JSON on stdout (for IDE integrations)."),
):
    """List the PyMCU libraries installed in this project."""
    project = _load_project()
    installed, problems = _installed_libraries(project)
    upstream = _installed_upstream(project)

    if json_output:
        print(json.dumps({
            "chip": project.chip,
            "board": project.board,
            "flavors": project.flavors,
            "libraries": [_installed_json(lib, project) for lib in installed],
            "upstream": [_upstream_json(entry) for entry in upstream],
            "collisions": find_module_collisions(installed),
            "invalid": problems,
        }))
        return

    for problem in problems:
        console.print(f"[bold red]Invalid library[/bold red] {problem}")

    if not installed and not upstream:
        console.print("[dim]No PyMCU libraries installed in this project.[/dim]")
        console.print("[dim]Add one with: pymcu install <name>[/dim]")
        return

    table = Table(title=f"Libraries for {project.chip or 'this project'}")
    table.add_column("Library")
    table.add_column("Version")
    table.add_column("Modules")
    table.add_column("Kind")
    table.add_column("Status")

    for lib in installed:
        reasons = check_compatibility(lib, chip=project.chip, flavors=project.flavors) \
            if project.chip else ["no board or target declared"]
        usable = not reasons
        if not usable and not all_targets:
            continue
        table.add_row(
            lib.name,
            lib.version,
            ", ".join(lib.modules),
            "library",
            "[green]ok[/green]" if usable else f"[yellow]{reasons[0]}[/yellow]",
        )

    for entry in upstream:
        reasons = []
        if project.chip and entry.layer != "native" and entry.layer not in project.flavors:
            declared = ", ".join(project.flavors) if project.flavors else "none"
            reasons.append(
                f"is written against the {entry.layer} layer, but this project "
                f"declares stdlib = [{declared}]"
            )
        usable = not reasons
        if not usable and not all_targets:
            continue
        table.add_row(
            entry.name,
            entry.version,
            ", ".join(entry.provides),
            "upstream",
            "[green]ok[/green]" if usable else f"[yellow]{reasons[0]}[/yellow]",
        )

    console.print(table)

    collisions = find_module_collisions(installed)
    for collision in collisions:
        console.print(f"[bold red]Collision:[/bold red] {collision}")


def search(
    query: str = typer.Argument("", help="Text to look for in names and summaries."),
    refresh: bool = typer.Option(False, "--refresh", help="Re-download the index first."),
    all_targets: bool = typer.Option(
        False, "--all", help="Include libraries that do not fit this project's chip."),
    json_output: bool = typer.Option(
        False, "--json", help="Emit the results as JSON on stdout (for IDE integrations)."),
):
    """Search the PyMCU library index."""
    fetched, source = fetch_index(refresh=refresh)
    index = fetched
    if not index:
        if json_output:
            print(json.dumps({
                "error": f"Could not reach the library index at {_index_url()}.",
                "detail": last_index_error(),
            }))
            raise typer.Exit(code=1)
        console.print(f"[red]Could not reach the library index at {_index_url()}.[/red]")
        if last_index_error():
            console.print(f"[dim]{last_index_error()}[/dim]")
        raise typer.Exit(code=1)
    if source == "stale-cache" and not json_output:
        console.print(
            "[yellow]Using a cached index older than 24 hours because its automatic "
            "refresh failed.[/yellow]"
        )
    elif source == "cache" and not json_output:
        console.print("[dim]Using the cached index (run with --refresh to update).[/dim]")

    chip, flavors = "", []
    if Path("pyproject.toml").exists():
        project = _load_project()
        chip, flavors = project.chip, project.flavors

    needle = query.strip().lower()

    if json_output:
        installed_names = set()
        if Path("pyproject.toml").exists():
            found, _ = _installed_libraries(_load_project())
            installed_names = {lib.distribution.lower() for lib in found}
        results = []
        for entry in sorted(_entries(index), key=lambda e: str(e.get("name", ""))):
            haystack = (f"{entry.get('name', '')} {entry.get('summary', '')} "
                        f"{' '.join(entry.get('categories', []))}")
            if needle and needle not in haystack.lower():
                continue
            reasons = entry_verdict(entry, chip, flavors) if chip else []
            if reasons and not all_targets:
                continue
            results.append(_entry_json(entry, reasons, installed_names, chip))
        print(json.dumps({
            "chip": chip, "flavors": flavors, "source": source, "libraries": results,
        }))
        return
    table = Table(title="PyMCU libraries")
    table.add_column("Name")
    table.add_column("Version")
    table.add_column("Summary")
    table.add_column("Targets")

    shown = 0
    for entry in sorted(_entries(index), key=lambda e: str(e.get("name", ""))):
        haystack = f"{entry.get('name', '')} {entry.get('summary', '')} {' '.join(entry.get('categories', []))}"
        if needle and needle not in haystack.lower():
            continue
        fits = not (chip and entry_verdict(entry, chip, flavors))
        if chip and not fits and not all_targets:
            continue
        table.add_row(
            str(entry.get("name", "")),
            str(entry.get("version", "")),
            str(entry.get("summary", "")),
            ", ".join(str(a) for a in entry.get("arch", [])) or "-",
        )
        shown += 1

    if shown == 0:
        console.print("[dim]Nothing matched.[/dim]")
        if chip and not all_targets:
            console.print(f"[dim]Only libraries usable on {chip} are shown; --all lists the rest.[/dim]")
        return

    console.print(table)
    console.print("[dim]Install with: pymcu install <name>[/dim]")
