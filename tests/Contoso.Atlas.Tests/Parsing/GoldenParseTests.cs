using Contoso.Atlas.Core.Parsing;
using Xunit;

namespace Contoso.Atlas.Tests.Parsing;

public sealed class GoldenParseTests
{
    [Fact]
    public async Task RefundWorkerRunbook_KeepsTheFabrikamDependencyRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await TestCorpus.ParseAsync("RB-refund-worker", ct);

        Assert.Contains(document.Sections.SelectMany(s => s.Blocks), b => b.Kind == BlockKind.Table &&
            b.Text.Contains("row: Service=RefundWorker; Dependency=Fabrikam Payments; Type=direct"));
        Assert.Equal("eng-all", document.AclGroup);
    }

    [Fact]
    public async Task FabrikamContract_SlaTableMatchesGoldenFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await TestCorpus.ParseAsync("CTR-FABRIKAM-2024", ct);
        var golden = await File.ReadAllTextAsync(Path.Combine("Golden", "CTR-FABRIKAM-2024.sla.txt"), ct);

        var sla = document.Sections.SelectMany(s => s.Blocks)
            .Single(b => b.Kind == BlockKind.Table && b.Text.Contains("99.95%"));
        Assert.Equal(golden.ReplaceLineEndings("\n").Trim(), sla.Text.Trim());
        Assert.True(sla.LastPage > sla.Page);                    // rebuilt across the page break
        Assert.Equal("fin-eng-restricted", document.AclGroup);
    }

    [Fact]
    public async Task ResilienceAdr_HasAcceptedStatusAndDate()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await TestCorpus.ParseAsync("ADR-0051", ct);

        Assert.Equal(new DateOnly(2025, 10, 2), document.SourceDate);
        Assert.Contains(document.Sections.Where(s => s.HeadingPath.Count == 0).SelectMany(s => s.Blocks),
            b => b.Text.StartsWith("Status: Accepted. Date: 2025-10-02.", StringComparison.Ordinal));
    }
}
