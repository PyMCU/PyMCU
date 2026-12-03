using FluentAssertions;
using PyMCU.Common;
using PyMCU.IR;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// The width-seed loop ends when a run grows no seed. Its bound is progress, not a count of
/// runs: a chain of slots that each learn their width through the one before it needs one run
/// per link (a fixed limit of five runs kept IR lowered with a width the compiler had just
/// found too narrow). The program-level case lives in tests/driver.
/// </summary>
public class WidthSeedsTests
{
    [Fact]
    public void A_seed_that_keeps_growing_past_the_lattice_is_diverged_and_names_where_it_grew_last()
    {
        var seeds = new WidthSeeds { MaxStepsPerKey = 1 };
        seeds.Require("f.a", DataType.UINT16, "", 3);
        seeds.Diverged.Should().BeFalse();
        seeds.Require("f.a", DataType.INT32, "m.py", 9);
        seeds.Diverged.Should().BeTrue();
        seeds.LastGrown.Should().Be(("f.a", "m.py", 9));
    }

    [Fact]
    public void A_seed_that_widens_through_every_width_is_not_diverged()
    {
        var seeds = new WidthSeeds();
        foreach (var t in new[] { DataType.UINT16, DataType.UINT32, DataType.INT32, DataType.FLOAT })
            seeds.Require("f.a", t);
        seeds.Diverged.Should().BeFalse();
    }

    [Fact]
    public void A_float_seed_is_never_narrowed_by_an_integer()
    {
        var seeds = new WidthSeeds();
        seeds.Require("f.a", DataType.FLOAT);
        seeds.BeginRun();
        seeds.Require("f.a", DataType.UINT8);
        seeds.Get("f.a").Should().Be(DataType.FLOAT);
        seeds.Grew.Should().BeFalse();
    }
}
