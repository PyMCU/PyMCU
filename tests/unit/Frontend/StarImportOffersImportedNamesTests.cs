using System.Collections.Generic;
using PyMCU.Frontend;
using Xunit;

namespace PyMCU.Tests.Frontend;

/// <summary>
/// `from m import *` offers what m defines and what it imports from another module, as in
/// Python, except the type intrinsics of pymcu.types (the importer has them already).
/// Refresh adds what a module offers once its compile-time branches were taken.
/// </summary>
public class StarImportOffersImportedNamesTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "m.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private const string M =
        "from pymcu.types import uint8\nfrom impl import f, g as h\nimport os\nX = 1\ndef own():\n    pass\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ImportedNamesAreOfferedAndTheTypeIntrinsicsAreNot(bool cpython)
    {
        var names = StarImportExpander.ExportedNames(Parse(M, cpython), includeImports: true);

        Assert.Contains("f", names);
        Assert.Contains("h", names);
        Assert.Contains("own", names);
        Assert.Contains("X", names);
        Assert.DoesNotContain("uint8", names);
        Assert.DoesNotContain("g", names);
        Assert.DoesNotContain("os", names);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnExplicitAllIsStillExactlyWhatIsOffered(bool cpython)
    {
        var names = StarImportExpander.ExportedNames(Parse("from impl import f\n__all__ = [\"own\"]\ndef own():\n    pass\n", cpython), includeImports: true);

        Assert.Equal(new List<string> { "own" }, names);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void RefreshAddsTheNamesAModuleOffersNow(bool cpython)
    {
        var imp = new ImportStmt("m", new List<string> { "*" });
        StarImportExpander.Expand(imp, Parse("def own():\n    pass\n", cpython));
        Assert.Equal(new List<string> { "own" }, imp.Symbols);

        StarImportExpander.Refresh(imp, Parse("from impl import f\ndef own():\n    pass\n", cpython));

        Assert.Equal(new List<string> { "own", "f" }, imp.Symbols);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReExportedNameTheImporterDefinesItselfIsNotOffered(bool cpython)
    {
        var imp = new ImportStmt("m", new List<string> { "*" });
        var importer = Parse("from m import *\ndef f():\n    pass\n", cpython);
        imp.Line = 1;

        StarImportExpander.Expand(imp, Parse(M, cpython), importer);

        Assert.DoesNotContain("f", imp.Symbols);
        Assert.Contains("own", imp.Symbols);
        Assert.Contains("h", imp.Symbols);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameTheModuleDefinesItselfIsStillOfferedWhateverTheImporterDoes(bool cpython)
    {
        var imp = new ImportStmt("m", new List<string> { "*" });
        var importer = Parse("from m import *\ndef own():\n    pass\n", cpython);

        StarImportExpander.Expand(imp, Parse(M, cpython), importer);

        Assert.Contains("own", imp.Symbols);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void APlainModuleImportIsABindingTheStarCarries(bool cpython)
    {
        var m = Parse("import mc as q\nimport md\nimport me as _p\nimport pkg.sub\nfrom mc import f\n", cpython);

        Assert.Equal(new List<(string, string)> { ("q", "mc"), ("md", "md") }, StarImportExpander.ModuleBindings(m));
        Assert.Equal(new List<string> { "f" }, StarImportExpander.ExportedNames(m, includeImports: true));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAllListDecidesWhichModuleBindingsTheStarCarries(bool cpython)
    {
        var m = Parse("import mc as q\nimport md as _p\n__all__ = [\"_p\"]\n", cpython);

        Assert.Equal(new List<(string, string)> { ("_p", "md") }, StarImportExpander.ModuleBindings(m));
        var imp = new ImportStmt("m", new List<string> { "*" });
        StarImportExpander.Expand(imp, m);
        Assert.Empty(imp.Symbols);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingWrittenBeforeTheStarDoesNotHideTheName(bool cpython)
    {
        var imp = new ImportStmt("m", new List<string> { "*" }) { Line = 2 };
        var importer = Parse("def f():\n    pass\nfrom m import *\n", cpython);

        StarImportExpander.Expand(imp, Parse(M, cpython), importer);

        Assert.Contains("f", imp.Symbols);
    }
}
