"""print() and arithmetic on an Optional field of a boxed instance look at the slot's tag.

`p = P(1); p.set(3); print(p.f)` printed None (the flat tag the name table holds is not the one the
slot's methods keep) and `a.f + 2` after `objs[0].f = 3` read the 4-byte payload as a float (2.0).
`p, q = q, p` over instances moved nothing; it is refused (emulator vs CPython: scratchpad/val14
x_print_opt, c_assign, x_print_opt_alias_w_alias, o_store_aliasread, c_swapobj).
"""

import json
import os
import subprocess
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]
PYMCUC = REPO / "build" / "bin" / "pymcuc"
STDLIB = REPO / "lib" / "src"

pytestmark = pytest.mark.skipif(
    not PYMCUC.exists(), reason="compiler binary not built (run `just build`)")

FRONTENDS = [pytest.param(False, id="csharp"), pytest.param(True, id="python")]

CLASS = ("from pymcu.types import uint8\nfrom pymcu.hal.console import print\n"
         "class P:\n    def __init__(self, v: uint8):\n        self.v = v\n        self.f = None\n"
         "    def set(self, x: uint8):\n        self.f = x\n")


def run(tmp_path: Path, source: str, py_parser: bool):
    (tmp_path / "main.py").write_text(CLASS + source)
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


def main_body(tmp_path: Path, source: str, py_parser: bool) -> list:
    proc = run(tmp_path, source, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    return [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_print_of_an_optional_field_tests_the_tag_it_loaded_from_the_slot(tmp_path, py_parser):
    body = main_body(tmp_path, "p = P(1)\np.set(3)\nprint(p.f)\n", py_parser)
    jumps = [i for i in body if i["$t"] == "jne" and i["src2"] == {"$t": "const", "value": 1}]
    assert jumps and all(j["src1"]["$t"] == "tmp" for j in jumps)      # the loaded tag, not main's `p_f$tag`


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_arithmetic_on_an_optional_field_read_through_a_name_takes_the_tag_path(tmp_path, py_parser):
    body = main_body(tmp_path, "a = P(1)\nb = P(2)\nobjs = [a, b]\nobjs[0].f = 3\nif a.f is not None:\n    print(a.f + 2)\n",
                     py_parser)
    assert not any(i["$t"] == "binary" and "fconst" in (i["src1"].get("$t"), i["src2"].get("$t")) for i in body)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_an_exchange_of_instances_is_refused(tmp_path, py_parser):
    proc = run(tmp_path, "p = P(1)\nq = P(2)\np, q = q, p\nprint(p.v)\n", py_parser)
    assert proc.returncode != 0
    assert "exchanges instances" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_binding_two_names_to_two_instances_is_not_an_exchange(tmp_path, py_parser):
    # `x, y = a, b` only aliases the objects; probe 753_unpack_of_instance_element_aliases_the_object.
    body = main_body(tmp_path, "a = P(1)\nb = P(2)\nx, y = a, b\nx.set(4)\nprint(a.v, y.v)\n", py_parser)
    assert body


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("use", ["print(q.v)\n", "print(q.f is None)\n", "q.v = 5\n"])
def test_a_name_bound_from_a_call_that_returned_an_instance_is_refused_not_read_as_zero(tmp_path, py_parser, use):
    # `q = ident(p)`: ident is a plain def with an untyped parameter, so q is only a handle (q.v read 0, q.v = 5 was lost)
    proc = run(tmp_path, "def ident(x):\n    return x\np = P(2)\nq = ident(p)\n" + use, py_parser)
    assert proc.returncode != 0
    assert "is a number here" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_the_payload_of_an_integer_union_is_not_loaded_as_a_float(tmp_path, py_parser):
    # a float load of an integer's bytes made rp2040/rp2350 print 0 for a uint8 3 (AVR copies raw bytes)
    body = main_body(tmp_path, "p = P(1)\np.set(3)\nprint(p.f)\n", py_parser)
    loads = [i for i in body if i["$t"] == "lind"]
    assert loads and all(i["dst"]["type"] != 6 for i in loads)       # 6 is FLOAT
