# tests/driver/test_board_files_match_the_layer.py
#
# A board file's [pins] and the CircuitPython layer's board file for the same board are two
# copies of one pin map. The build uses the file's copy when no layer is active, and the
# layer's copy when one is, so the two must say the same thing or the same program maps
# its pins differently depending on the stdlib it was built against.

import ast
from pathlib import Path

import pytest

from src.driver.core.boards import BOARD_PINS

REPO = Path(__file__).resolve().parents[2]
LAYER_BOARDS = REPO / "external" / "pymcu-circuitpython" / "src" / "pymcu_circuitpython" / "boards"

if not LAYER_BOARDS.is_dir():
    pytest.skip("the CircuitPython layer is not checked out", allow_module_level=True)


def _layer_strings(path: Path) -> dict[str, str]:
    """Every `NAME = "string"` at module level, read rather than imported (see the scaffold test)."""
    out: dict[str, str] = {}
    for node in ast.parse(path.read_text()).body:
        if isinstance(node, ast.Assign) and isinstance(node.value, ast.Constant) \
                and isinstance(node.value.value, str):
            for target in node.targets:
                if isinstance(target, ast.Name):
                    out[target.id] = node.value.value
    return out


BOARDS = sorted(
    name for name, data in BOARD_PINS.items()
    if data.get("pins") and (LAYER_BOARDS / f"{name}.py").is_file()
)


def test_some_board_file_has_a_layer_file_to_compare_with():
    assert BOARDS, "no board file with [pins] has a layer board file; the comparison checks nothing"


@pytest.mark.parametrize("board", BOARDS)
def test_the_pins_match_the_layer_board_file(board):
    layer = _layer_strings(LAYER_BOARDS / f"{board}.py")

    assert layer == BOARD_PINS[board]["pins"], (
        f"src/driver/boards/{board}.toml [pins] and "
        f"pymcu_circuitpython/boards/{board}.py disagree; change both")
