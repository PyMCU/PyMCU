/*
 * -----------------------------------------------------------------------------
 * PyMCU Compiler (pymcuc)
 * Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
 *
 * SPDX-License-Identifier: MIT
 * -----------------------------------------------------------------------------
 */

using Xunit;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;

namespace PyMCU.UnitTests;

/// <summary>
/// RFC 0015 on arena storage: an arena buffer's VALUE is an offset into `_arena`,
/// not an address, so every place the pair's pointer half crosses into storage
/// that keeps no provenance (an outlined call's pointer parameter, a heap-list
/// element) it must be marshaled to the absolute `_arena + off`, and every place
/// the name survives (a binding, a tuple slot) `x[i]` must lower through
/// `arena.read8`, never `bald` on the offset. The name, slot width, flash-dispatch,
/// and scope-shadowing causes each pin the lowering they fix.
/// </summary>
public class ArenaBufferPairTests
{
    private const string Prelude =
        "import pymcu.arena as _pymcu_arena\n" +
        "from pymcu.chips.atmega328p import GPIOR0\n" +
        "from pymcu.types import uint8, uint16, inline\n\n";

    // Same fixture ArenaAllocatorTests documents: pymcu.arena is real stdlib code and
    // needs its AST handed in, with a nonzero ARENA_SIZE or alloc()'s own bounds guard
    // folds to an unconditional MemoryError at compile time.
    private static readonly ProgramNode ArenaModuleAst = new Parser(new Lexer(
        System.Text.RegularExpressions.Regex.Replace(
            File.ReadAllText(FindRepoFile("lib/src/pymcu/arena.py")),
            @"^ARENA_SIZE: uint16 = \d+$", "ARENA_SIZE: uint16 = 64",
            System.Text.RegularExpressions.RegexOptions.Multiline))
        .Tokenize()).ParseProgram();

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(
            $"could not find '{relativePath}' walking up from {AppContext.BaseDirectory}");
    }

    private static ProgramIR Generate(string body) =>
        new IRGenerator().Generate(
            new Parser(new Lexer(Prelude + body).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode> { ["pymcu.arena"] = ArenaModuleAst },
            new DeviceConfig { Arch = "avr" });

    private static IEnumerable<Instruction> All(ProgramIR ir) => ir.Functions.SelectMany(f => f.Body);

    [Fact]
    public void ModuleRuntimeBuffer_BindsTheBareGlobalName()
    {
        // The runtime-arena assign used to write `main.buf`/`main.buf__arena_len`
        // while every read resolved the bare global `buf` -- two storages, the
        // written one unreferenced. One name must answer both sides.
        var ir = Generate(
            "n: uint16 = 5\n" +
            "buf = bytearray(n)\n" +
            "x: uint16 = len(buf)\n");

        var main = ir.Functions.Single(f => f.Name == "main");
        Assert.Contains(main.Body,
            i => i is Copy cp && cp.Dst is Variable { Name: "buf" });
        Assert.DoesNotContain(main.Body,
            i => i is Copy cp && cp.Dst is Variable { Name: "main.buf" });
    }

    [Fact]
    public void ModuleRuntimeBuffer_OffsetAndLenSlotsAreUint16()
    {
        // An arena offset is a uint16; a byte-wide global slot wrapped it to 0.
        var ir = Generate(
            "n: uint16 = 5\n" +
            "buf = bytearray(n)\n" +
            "x: uint16 = len(buf)\n");

        var main = ir.Functions.Single(f => f.Name == "main");
        Assert.Contains(main.Body,
            i => i is Copy cp && cp.Dst is Variable { Name: "buf", Type: DataType.UINT16 });
        Assert.Contains(main.Body,
            i => i is Copy cp && cp.Dst is Variable { Name: "buf__arena_len", Type: DataType.UINT16 });
    }

    [Fact]
    public void OutlinedCall_MarshalsTheArenaOffsetToAnAbsolutePointer()
    {
        // A bytearray parameter of a real subroutine is a POINTER (`bald`), but an
        // arena name's value is an offset -- the call must pass `_arena + off`.
        var ir = Generate(
            "def fill(buf: bytearray) -> None:\n" +
            "    for i in range(len(buf)):\n" +
            "        buf[i] = i + 1\n" +
            "n: uint16 = 5\n" +
            "buf = bytearray(n)\n" +
            "fill(buf)\n");

        var main = ir.Functions.Single(f => f.Name == "main");
        Assert.Contains(main.Body,
            i => i is Binary b && b.Src1 is ArrayBase { ArrayName: "pymcu_arena__arena" });
        Assert.Contains(main.Body,
            i => i is Call c && c.FunctionName == "fill");
    }

    [Fact]
    public void CalleeBody_DoesNotLeakTheModuleArenaName()
    {
        // `buf` inside fill() is the parameter, not the module global of the same
        // spelling: the callee measures its own hidden length and dereferences the
        // pointer it was handed, never the caller's arena bookkeeping.
        var ir = Generate(
            "def fill(buf: bytearray) -> uint8:\n" +
            "    return len(buf)\n" +
            "n: uint16 = 5\n" +
            "buf = bytearray(n)\n" +
            "x: uint8 = fill(buf)\n");

        var fill = ir.Functions.Single(f => f.Name == "fill");
        string dump = string.Join("\n", fill.Body.Select(i => i.ToString()));
        Assert.Contains("__len_buf", dump);
        Assert.DoesNotContain("buf__arena_len", dump);
    }

    [Fact]
    public void TupleReturnedArenaBuffer_IndexesThroughTheArena()
    {
        // `r[0][i]` where r[0] is an arena buffer returned in a tuple: the slot
        // carries the OFFSET, so the subscript reads `_arena[off + i]` through
        // read8 -- a `bald` would dereference the offset as an address.
        var ir = Generate(
            "def mk(n: uint16):\n" +
            "    b = bytearray(n)\n" +
            "    b[0] = 7\n" +
            "    return b, n\n" +
            "n: uint16 = GPIOR0.value\n" +
            "r = mk(n)\n" +
            "x: uint8 = r[0][0]\n");

        var main = ir.Functions.Single(f => f.Name == "main");
        Assert.Contains(main.Body,
            i => i is ArrayLoad { ArrayName: "pymcu_arena__arena" });
        Assert.DoesNotContain(main.Body,
            i => i is BytearrayLoad);
    }

    [Fact]
    public void DeclaredBufferListLiteral_StoresPointerAndLengthPerElement()
    {
        // `xs: list[bytearray] = [b]` at four bytes an element: the marshaled
        // `_arena + off` pointer at +0, the uint16 length at +2. The default
        // capacity is 8 slots, so the payload is 2 + 8*4 bytes.
        var ir = Generate(
            "n: uint16 = 5\n" +
            "b = bytearray(n)\n" +
            "xs: list[bytearray] = [b]\n" +
            "x: uint16 = len(xs[0])\n");

        var main = ir.Functions.Single(f => f.Name == "main");
        Assert.Contains(main.Body,
            i => i is GcAlloc g && g.Size is Constant { Value: 34 });
        Assert.Contains(main.Body,
            i => i is Binary b2 && b2.Src1 is ArrayBase { ArrayName: "pymcu_arena__arena" });
        Assert.True(main.Body.Count(i => i is StoreIndirect) >= 4);
    }

    [Fact]
    public void RuntimeIndexedConstTable_ReadsFlashNotSram()
    {
        // A `for` over a long literal materializes a flash table (`__cttab_` or
        // `__forseq_`) and the counter loop subscripts it at run time; the pair
        // dispatch must not answer `ald` for it -- SRAM there holds recycled
        // bytes, and this read feeds the decimal printer's divisor loop in
        // real programs.
        var ir = Generate(
            "def pick() -> uint8:\n" +
            "    t: uint8 = 0\n" +
            "    for d in [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]:\n" +
            "        t = t + d\n" +
            "    return t\n" +
            "x: uint8 = pick()\n");

        Assert.Contains(All(ir), i => i is ArrayLoadFlash);
        Assert.DoesNotContain(All(ir),
            i => i is ArrayLoad al && al.ArrayName.StartsWith("__cttab_"));
        Assert.DoesNotContain(All(ir),
            i => i is ArrayLoad al && al.ArrayName.StartsWith("__forseq_"));
    }

    [Fact]
    public void BytearrayOfAnArenaBuffer_CopiesThroughTheLength()
    {
        // `b2 = bytearray(b1)` is the copy constructor: alloc() gets the pair's
        // length half, the destination's len slot copies it, and a run-time loop
        // moves the bytes through arena read8/write8 (`self._pre_brightness_buffer
        // = bytearray(self._post_brightness_buffer)` in adafruit_pixelbuf). Before
        // this the bare expression reached alloc() itself -- the source's arena
        // OFFSET was the size and no byte was copied.
        var ir = Generate(
            "n: uint8 = GPIOR0.value + 3\n" +
            "b1 = bytearray(n)\n" +
            "b2 = bytearray(b1)\n");

        var main = ir.Functions.Single(f => f.Name == "main");
        // alloc()'s `n` binds the SOURCE's length slot -- the inline expansion
        // spells the argument name inside `_arena_pos + n`, so the pair's length
        // half is the size, not the offset value the bare name evaluates to.
        Assert.Contains(main.Body,
            i => i is Binary b3
                 && b3.Src1 is Variable { Name: "pymcu_arena__arena_pos" }
                 && b3.Src2 is Variable { Name: "b1__arena_len" });
        // ...and the destination's len slot copies that same length.
        Assert.Contains(main.Body,
            i => i is Copy cp
                 && cp.Src is Variable { Name: "b1__arena_len" }
                 && cp.Dst is Variable { Name: "b2__arena_len" });
        // The byte copy lowers through the arena helpers, not an address deref.
        Assert.Contains(main.Body, i => i is ArrayLoad { ArrayName: "pymcu_arena__arena" });
        Assert.Contains(main.Body, i => i is ArrayStore { ArrayName: "pymcu_arena__arena" });
        Assert.DoesNotContain(main.Body, i => i is BytearrayLoad);
    }
}
