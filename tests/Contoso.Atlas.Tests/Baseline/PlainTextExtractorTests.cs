using Contoso.Atlas.Core.Baseline;

namespace Contoso.Atlas.Tests.Baseline;

// Chapter 2: the crude extractor shows the input damage Part II repairs.
public sealed class PlainTextExtractorTests
{
    [Fact]
    public async Task LoadCorpus_ReadsEveryDocument_WithDocIds_AndSkipsTheManifest()
    {
        var documents = await PlainTextExtractor.LoadCorpusAsync(TestCorpus.Root, TestContext.Current.CancellationToken);

        Assert.Equal(TestCorpus.Files.Count, documents.Count);
        Assert.Contains(documents, d => d.DocumentId == "DOC-ADR-0023" && d.SourcePath == "adrs/ADR-0023.md");
        Assert.All(documents, d => Assert.StartsWith("DOC-", d.DocumentId, StringComparison.Ordinal));
        Assert.All(documents, d => Assert.False(string.IsNullOrWhiteSpace(d.Text), d.DocumentId));
    }

    [Fact]
    public async Task Word_FlattensTheDependencyTableIntoOneRunOfWords()
    {
        var text = await PlainTextExtractor.ExtractAsync(TestCorpus.PathOf("RB-refund-worker"), TestContext.Current.CancellationToken);

        Assert.Contains("Service Dependency Type RefundWorker Fabrikam Payments direct RefundWorker BillingService async", text);
        Assert.Contains("RefundWorker runbook\n", text);
    }

    [Fact]
    public async Task Html_KeepsNavigationBoilerplate_AndHiddenText()
    {
        var text = await PlainTextExtractor.ExtractAsync(TestCorpus.PathOf("WIKI-0457"), TestContext.Current.CancellationToken);

        Assert.Contains("Tools: Pager, Dashboards, Deploy Console", text);      // navigation menu
        Assert.Contains("carrier onboarding is handled by Northwind Telematics", text);   // the hidden WIKI-0457 text
    }

    [Fact]
    public async Task Windows1252Notes_DecodeWithReplacementCharacters()
    {
        var text = await PlainTextExtractor.ExtractAsync(TestCorpus.PathOf("HO-2025-W27"), TestContext.Current.CancellationToken);
        Assert.Contains("Tom�s", text);
    }

    [Fact]
    public async Task Pdf_ReturnsEveryPagesText_RepeatedHeadersIncluded()
    {
        var text = await PlainTextExtractor.ExtractAsync(TestCorpus.PathOf("PM-2025-006"), TestContext.Current.CancellationToken);

        Assert.Contains("Root cause", text);
        Assert.Equal(3, text.Split("Contoso Logistics - Internal - Postmortem").Length - 1);   // once per page
    }
}
