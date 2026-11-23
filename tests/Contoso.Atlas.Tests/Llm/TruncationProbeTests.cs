using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Tests.Llm;

// Chapter 3: the truncation probe flags calls the model didn't read in full.
public sealed class TruncationProbeTests
{
    private static TruncationProbe Probe(double? minRatio = null) =>
        new(Options.Create(new TruncationProbeOptions { MinRatio = minRatio }));

    [Fact]
    public void MissingCount_IsSuspect()
    {
        var verdict = Probe().Check(3000, null, 4096);
        Assert.Equal(new ProbeVerdict(true, "provider reported no prompt token count"), verdict);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4032)]      // within the 64-token ceiling slack
    public void CountAtTheLoadedContext_IsSuspect(long reported)
    {
        var verdict = Probe().Check(12000, reported, 4096);
        Assert.True(verdict.Suspect);
        Assert.Equal($"reported {reported} is at the loaded context 4096", verdict.Reason);
    }

    [Fact]
    public void UncalibratedProbe_RunsOnlyTheCeilingTest()
    {
        // Far below the estimate, but nowhere near the ceiling: without a calibrated ratio nothing fires.
        Assert.Equal(new ProbeVerdict(false, "ok"), Probe().Check(12000, 6000, 16384));
    }

    [Fact]
    public void CalibratedProbe_FlagsCountsBelowTheMargin()
    {
        var probe = Probe(minRatio: 0.9);
        Assert.True(probe.Check(12000, 6000, 16384).Suspect);
        Assert.False(probe.Check(12000, 11500, 16384).Suspect);
    }

    [Fact]
    public void Calibrate_TakesTheLowestFittingRatioLessSlack()
    {
        var ratio = TruncationProbe.Calibrate([(1000, 1100), (2000, 1900), (4000, 4200)]);
        Assert.Equal(0.95 - 0.05, ratio, 10);
        Assert.Equal(0.85, TruncationProbe.Calibrate([(1000, 950)], slack: 0.1), 10);
    }

    [Fact]
    public void DefaultCeilingSlack_Is64Tokens()
    {
        Assert.Equal(64, new TruncationProbeOptions().CeilingSlackTokens);
        Assert.Null(new TruncationProbeOptions().MinRatio);
    }
}
