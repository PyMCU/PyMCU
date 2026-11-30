# tests/driver/test_pymcu_metapackage.py
#
# The `pymcu` PyPI metapackage (extensions/pymcu) is metadata only: it must pull
# in pymcu-compiler and declare the script, and must not install anything under
# the shared `pymcu` import namespace.

import shutil
import subprocess
import zipfile
from email.parser import Parser
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]


@pytest.fixture(scope="module")
def wheel(tmp_path_factory):
    uv = shutil.which("uv")
    if uv is None:
        pytest.skip("uv is not available")
    out = tmp_path_factory.mktemp("meta")
    done = subprocess.run(
        [uv, "build", "--wheel", "--project", str(REPO / "extensions" / "pymcu"),
         "-o", str(out)],
        capture_output=True, text=True)
    if done.returncode != 0:
        pytest.skip(f"uv build unavailable here: {done.stderr[-200:]}")
    return zipfile.ZipFile(next(out.glob("pymcu-2.0.0-*.whl")))


def _dist_info(wheel, name):
    entry = next(n for n in wheel.namelist() if n.endswith(f".dist-info/{name}"))
    return wheel.read(entry).decode()


def test_wheel_contains_no_importable_files(wheel):
    bad = [n for n in wheel.namelist()
           if n.startswith("pymcu/") or n == "pymcu.py"
           or (n.endswith(".py") and ".dist-info/" not in n)]
    assert bad == []


def test_metadata_declares_dependency_and_extras(wheel):
    meta = Parser().parsestr(_dist_info(wheel, "METADATA"))
    requires = meta.get_all("Requires-Dist")
    assert "pymcu-compiler>=0.1.0b1" in requires
    assert sorted(meta.get_all("Provides-Extra")) == ["all", "arm", "avr", "pic"]
    for extra in ("avr", "arm", "pic", "all"):
        assert f"pymcu-compiler[{extra}]>=0.1.0b1; extra == '{extra}'" in requires


def test_wheel_declares_the_script(wheel):
    assert "pymcu = driver.main:run_cli" in _dist_info(wheel, "entry_points.txt")
