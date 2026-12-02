# -----------------------------------------------------------------------------
# PyMCU CLI Driver -- board/chip catalog (`pymcu boards`)
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
# -----------------------------------------------------------------------------
# Machine-readable catalog of the boards and chips this installation supports.
# IDE integrations (VS Code / JetBrains) consume `pymcu boards --json` instead
# of hardcoding board lists that drift from BOARD_CHIPS/BOARD_GROUPS.
# -----------------------------------------------------------------------------

import json as _json
from pathlib import Path

import typer
from rich.console import Console
from rich.table import Table

from ..core.boards import (BOARD_CHIPS, BOARD_GROUPS, _read_board_file, board_label, chip_label,
                           default_programmer, default_toolchain, local_board)

console = Console()


def _catalog() -> dict:
    from .new import get_available_chips

    group_of = {b: g for g, names in BOARD_GROUPS.items() for b in names}
    boards = [
        {
            "name": name,
            "chip": chip,
            "group": group_of.get(name),
            "toolchain": default_toolchain(chip),
            "programmer": default_programmer(chip),
        }
        for name, chip in BOARD_CHIPS.items()
    ]
    # Boards the project in the current directory describes in boards/*.toml.
    for path in sorted(Path("boards").glob("*.toml")) if Path("pyproject.toml").is_file() else ():
        try:
            chip = _read_board_file(path)["chip"]
        except ValueError:
            continue  # `pymcu build` is where a broken board file gets reported
        boards = [b for b in boards if b["name"] != path.stem] + [{
            "name": path.stem, "chip": chip, "group": "This project",
            "toolchain": default_toolchain(chip), "programmer": default_programmer(chip),
        }]
    return {
        "boards": boards,
        "groups": BOARD_GROUPS,
        "chips": get_available_chips(),
    }


def boards(
    json_output: bool = typer.Option(
        False, "--json", help="Emit the catalog as JSON on stdout (for IDE integrations)."),
) -> None:
    """List the boards and chips supported by this PyMCU installation."""
    catalog = _catalog()

    if json_output:
        print(_json.dumps(catalog))
        return

    table = Table(title="Supported boards")
    table.add_column("Board", style="bold")
    table.add_column("Name", style="dim")
    table.add_column("Chip")
    table.add_column("Group", style="dim")
    table.add_column("Toolchain", style="dim")
    table.add_column("Programmer", style="dim")
    for b in catalog["boards"]:
        # The key is what goes in pyproject.toml; the name is what is on the box.
        table.add_row(b["name"], board_label(b["name"], local_board(Path(), b["name"])
                                              if b["group"] == "This project" else None),
                      chip_label(b["chip"]),
                      b["group"] or "-", b["toolchain"], b["programmer"])
    console.print(table)

    if catalog["chips"]:
        console.print(
            f"\nInstalled chip definitions ({len(catalog['chips'])}): "
            + ", ".join(catalog["chips"]))
    else:
        console.print("\n[yellow]pymcu-stdlib not installed -- no chip definitions found.[/]")
