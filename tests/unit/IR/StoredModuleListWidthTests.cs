using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A module list a program stores into becomes an array whose element holds every value stored:
/// the width of an unannotated local comes from what it is bound to, and a value of unknown
/// width gets an element that cannot truncate it. A list whose stores are all small stays small.
/// Read off the element type of the array instructions, under both front ends.
/// </summary>
public class StoredModuleListWidthTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static DataType ElemOf(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        var ir = new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
        return ir.Functions.SelectMany(f => f.Body).Select(i => i switch
        {
            ArrayStore s when s.ArrayName.EndsWith("L") => (DataType?)s.ElemType,
            ArrayLoad l when l.ArrayName.EndsWith("L") => l.ElemType,
            _ => null,
        }).First(t => t != null)!.Value;
    }

    private const string Tail = "def main():\n    f()\n    x: uint32 = L[0]\nmain()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedLocalBoundToALargeLiteralWidensTheElement(bool cpython) =>
        Assert.Equal(DataType.UINT32, ElemOf("L = [1, 2, 3]\ndef f():\n    v = 70000\n    L[0] = v\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedLocalBoundTwiceTakesTheWiderValue(bool cpython) =>
        Assert.Equal(DataType.UINT16, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    v = 5\n    v = 300\n    L[0] = v\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AValueOfUnknownWidthGetsAnElementThatCannotTruncateIt(bool cpython) =>
        Assert.Equal(DataType.INT32, ElemOf(
            "L = [1, 2, 3]\ndef g():\n    return 70000\ndef f():\n    L[0] = g()\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedParameterIsTheUntypedInt(bool cpython) =>
        Assert.Equal(DataType.INT16, ElemOf(
            "L = [1, 2, 3]\ndef f(p):\n    v = p\n    L[0] = v\n" + Tail.Replace("f()", "f(1000)"), cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AListWhoseStoresAreAllSmallStaysSmall(bool cpython) =>
        Assert.Equal(DataType.UINT8, ElemOf("L = [1, 2, 3]\ndef f():\n    v = 5\n    L[0] = v\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopCounterStoredIntoTheListKeepsTheElementSmall(bool cpython) =>
        Assert.Equal(DataType.UINT8, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    for i in range(3):\n        L[i] = i\n" + Tail, cpython));

    // A binding that is arithmetic, an augmented write or a self-reference leaves the width of the
    // compiled local to inference this scan does not run: the element must hold any value.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAugmentedLocalGetsAnElementThatCannotTruncateIt(bool cpython) =>
        Assert.Equal(DataType.INT32, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    v = 200\n    v += 100\n    L[0] = v\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALocalRebuiltFromItselfGetsAnElementThatCannotTruncateIt(bool cpython)
    {
        Assert.Equal(DataType.INT32, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    v = 200\n    v = v + 100\n    L[0] = v\n" + Tail, cpython));
        Assert.Equal(DataType.INT32, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    v = 100\n    for i in range(3):\n        v = v * 2\n    L[0] = v\n" + Tail, cpython));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ASumOfTwoByteNamesGetsAnElementThatCannotTruncateIt(bool cpython) =>
        Assert.Equal(DataType.INT32, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    a: uint8 = 200\n    b: uint8 = 100\n    v = a + b\n    L[0] = v\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANegativeLiteralLocalGivesASignedElement(bool cpython) =>
        Assert.Equal(DataType.INT16, ElemOf("L = [1, 2, 3]\ndef f():\n    v = -1\n    L[0] = v\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopVariableOfALargeRangeGivesAWideElement(bool cpython) =>
        Assert.Equal(DataType.UINT16, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    for i in range(1000):\n        L[0] = i\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ASwapOfTheListsOwnElementsKeepsTheLiteralWidth(bool cpython)
    {
        Assert.Equal(DataType.UINT8, ElemOf("L = [7, 8]\ndef f():\n    L[0], L[1] = L[1], L[0]\n" + Tail, cpython));
        Assert.Equal(DataType.UINT8, ElemOf("L = [7, 8]\ndef f():\n    t = L[1]\n    L[1] = L[0]\n    L[0] = t\n" + Tail, cpython));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnElementOfAnAnnotatedArrayContributesItsDeclaredType(bool cpython) =>
        Assert.Equal(DataType.UINT16, ElemOf(
            "M: uint16[2] = [1, 2]\nL = [1, 2, 3]\ndef f():\n    L[0] = M[1]\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ArithmeticOnTheListsOwnElementIsUnknownWidth(bool cpython) =>
        Assert.Equal(DataType.INT32, ElemOf(
            "L = [1, 2, 3]\ndef f():\n    L[0] = L[1] + 1\n" + Tail, cpython));

    // `L[0] = M[1]` copies a value of M's element type: L holds whatever M ends up holding,
    // however the stores into M are ordered against the read.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadOfAnotherStoredListTakesItsFinalWidth(bool cpython)
    {
        Assert.Equal(DataType.UINT32, ElemOf(
            "L = [1, 2, 3]\nM = [4, 5, 6]\ndef f():\n    L[0] = M[1]\n    M[2] = 70000\n" + Tail, cpython));
        Assert.Equal(DataType.UINT32, ElemOf(
            "L = [1, 2, 3]\nM = [4, 5, 6]\ndef f():\n    M[2] = 70000\n    L[0] = M[1]\n" + Tail, cpython));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadOfAnotherStoredListWhoseStoresAreSmallStaysSmall(bool cpython) =>
        Assert.Equal(DataType.UINT8, ElemOf(
            "L = [1, 2, 3]\nM = [4, 5, 6]\ndef f():\n    L[0] = M[1]\n    M[2] = 7\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AChainOfCopiesCarriesTheWidestWidthBack(bool cpython) =>
        Assert.Equal(DataType.UINT16, ElemOf(
            "L = [1, 2]\nM = [3, 4]\nN = [5, 6]\ndef f():\n    L[0] = M[0]\n    M[1] = N[0]\n    N[1] = 300\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoListsCopyingEachOtherShareTheWiderWidth(bool cpython) =>
        Assert.Equal(DataType.UINT16, ElemOf(
            "L = [1, 2]\nM = [3, 4]\ndef f():\n    L[0] = M[0]\n    M[1] = L[1]\n    M[0] = 300\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadOfAListNothingStoresIntoTakesItsLiteralWidth(bool cpython) =>
        Assert.Equal(DataType.UINT32, ElemOf(
            "L = [1, 2]\nM = [70000, 4]\ndef f():\n    L[0] = M[1]\n" + Tail, cpython));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALocalArrayNamedLikeAListIsNotThatList(bool cpython) =>
        Assert.Equal(DataType.UINT32, ElemOf(
            "L = [1, 2]\nM = [3, 4]\ndef f():\n    M: uint32[2] = [70000, 1]\n    L[0] = M[1]\n    M[0] = 1\n" + Tail, cpython));
}
