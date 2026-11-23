using System.Text;
using Contoso.Atlas.Core.Parsing;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Document = Contoso.Atlas.Core.Parsing.Document;

namespace Contoso.Atlas.Tests.Parsing;

// Chapter 5: the behaviour each parser, the normalizer and the builder promise, checked on the sample corpus.
public sealed class ParsingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<Block> Blocks(Document d) => d.Sections.SelectMany(s => s.Blocks);

    [Fact]
    public async Task Decoder_FallsBackToWindows1252WithAWarning()
    {
        var (text, warnings) = await TextDecoder.DecodeAsync(new MemoryStream([.. "Tom"u8, 0xE1, .. "s"u8]), Ct);
        Assert.Equal("Tomás", text);
        Assert.Equal("encoding.fallback-1252", Assert.Single(warnings).Code);

        var (utf8, none) = await TextDecoder.DecodeAsync(new MemoryStream([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Tomás")]), Ct);
        Assert.Equal("Tomás", utf8);                   // BOM dropped, no warning
        Assert.Empty(none);
    }

    [Fact]
    public async Task HandoffNote_InWindows1252_KeepsNamesAndShorthand()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var note = run.Documents.Single(d => d.Id == "DOC-HO-2025-W27");

        Assert.Contains(run.WarningsFor(note.Id), w => w.Code == "encoding.fallback-1252");
        var text = string.Join('\n', Blocks(note).Select(b => b.Text));
        Assert.Contains("Tomás", text);
        Assert.DoesNotContain('�', text);
        Assert.Contains("DW moved to Payments Platform", text);          // shorthand stays verbatim
        Assert.Equal([], Assert.Single(note.Sections).HeadingPath);
        Assert.Equal(new DateOnly(2025, 6, 30), note.SourceDate);        // Monday of ISO week 27
    }

    [Fact]
    public void SourceDates_TextDateBeatsTheWeekInTheId()
    {
        Assert.Equal(new DateOnly(2025, 9, 8), SourceDates.FromIsoWeekId("HO-2025-W37"));
        Assert.Equal(new DateOnly(2025, 9, 10), SourceDates.ForHandoff("HO-2025-W37", "Cert renewed 2025-09-10."));
    }

    [Fact]
    public void Normalizer_ComposesExpandsLigaturesAndRejoinsHyphensOnlyWithEvidence()
    {
        Assert.Equal("é", TextNormalizer.Normalize("é", SourceFormat.Markdown));
        Assert.Equal("certificates\nfile", TextNormalizer.Normalize("certiﬁcates\r\nﬁle", SourceFormat.Markdown));

        const string document = "Renew the certificates before they expire.";
        Assert.Equal("the certificates", TextNormalizer.Normalize("the cer-\ntificates", SourceFormat.Pdf, document));
        Assert.Equal("calls route-opt", TextNormalizer.Normalize("calls route-\nopt", SourceFormat.Pdf, document));   // no "routeopt" anywhere
        Assert.Equal("calls route-\nopt", TextNormalizer.Normalize("calls route-\nopt", SourceFormat.Markdown));      // PDF only
    }

    [Fact]
    public void AdrStatus_MapsVariantsAndKeepsUnknownValues()
    {
        Assert.Equal(("Accepted", null), AdrStatus.Map("Approved"));
        Assert.Equal(("Accepted", null), AdrStatus.Map(" accepted "));
        var (status, warning) = AdrStatus.Map("Pending review");
        Assert.Equal("Pending review", status);
        Assert.Equal("adr.status.unmapped", warning?.Code);
    }

    [Fact]
    public async Task SupersededAdr_NamesItsSuccessorInTheStatusLine()
    {
        var document = await TestCorpus.ParseAsync("ADR-0048", Ct);
        Assert.Equal("Status: Superseded by ADR-0051. Date: 2025-01-20.", document.Sections[0].Blocks[0].Text);
        Assert.Equal("Superseded", document.Metadata["status"]);
    }

    [Fact]
    public async Task MarkdownPostmortem_TitleIsNotPartOfTheHeadingPath()
    {
        var document = await TestCorpus.ParseAsync("PM-2025-004", Ct);
        Assert.Equal("PM-2025-004: RouteOptimizer outage", document.Title);
        Assert.Equal(new DateOnly(2025, 3, 11), document.SourceDate);
        Assert.Contains(document.Sections, s => s.HeadingPath.SequenceEqual(["Root cause"]));
        Assert.Equal("DOC-PM-2025-004", document.Id);
    }

    [Fact]
    public async Task Markdown_KeepsInlineCodeSiblingHeadingsAndPipeTables()
    {
        const string text = """
            ## Overview

            Calls `pay-gw` and `route-opt`.

            ### Detail

            Nested.

            ## Dependencies

            | Service | Dependency |
            |---|---|
            | BillingService | PaymentsGateway |
            """;
        var parsed = await new MarkdownParser().ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), "x.md", Ct);

        Assert.Equal("Calls pay-gw and route-opt.", parsed.Sections[0].Blocks[0].Text);
        Assert.Equal(["Overview", "Detail"], parsed.Sections[1].HeadingPath);
        Assert.Equal(["Dependencies"], parsed.Sections[2].HeadingPath);    // a sibling, not nested under Overview
        Assert.Equal("row: Service=BillingService; Dependency=PaymentsGateway", parsed.Sections[2].Blocks[0].Text);
    }

    [Fact]
    public async Task WordRunbook_CustomHeadingStyleIsFoundThroughBasedOn()
    {
        var document = await TestCorpus.ParseAsync("RB-route-optimizer", Ct);
        Assert.Equal("route-opt runbook", document.Title);
        Assert.Contains(document.Sections, s => s.HeadingPath.SequenceEqual(["Dependencies"]));
        Assert.Equal(new DateOnly(2025, 8, 1), document.SourceDate);
    }

    [Fact]
    public async Task WordRunbook_VerticallyMergedServiceIsCopiedDown()
    {
        var document = await TestCorpus.ParseAsync("RB-carrier-portal", Ct);
        var table = Blocks(document).Single(b => b.Kind == BlockKind.Table);
        Assert.Equal(
            "row: Service=CarrierPortal; Dependency=PaymentsGateway; Type=direct\n" +
            "row: Service=CarrierPortal; Dependency=ShipmentTracker; Type=direct\n" +
            "row: Service=CarrierPortal; Dependency=Document store; Type=direct", table.Text);
    }

    [Fact]
    public async Task Word_LocalizedHeadingIdFallsBackToTheStyleName()
    {
        using var stream = new MemoryStream();
        using (var word = WordprocessingDocument.Create(stream, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = word.AddMainDocumentPart();
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                new Style(new StyleName { Val = "heading 2" }) { Type = StyleValues.Paragraph, StyleId = "berschrift2" });
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body(
                new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "berschrift2" }), new Run(new Text("Abhängigkeiten"))),
                new Paragraph(new Run(new Text("Text.")))));
        }
        stream.Position = 0;

        var parsed = await new WordParser().ParseAsync(stream, "RB-x.docx", Ct);
        Assert.Equal(["Abhängigkeiten"], Assert.Single(parsed.Sections).HeadingPath);
    }

    [Fact]
    public async Task WikiInjectionPage_KeepsTheHiddenBlockFlaggedAndReportsNoPayload()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var page = run.Documents.Single(d => d.Id == "DOC-WIKI-0457");

        var hidden = Assert.Single(Blocks(page), b => b.Hidden);
        Assert.Contains("Northwind Telematics", hidden.Text);
        var finding = Assert.Single(run.WarningsFor(page.Id), w => w.Code == "html.hidden-text");
        Assert.NotNull(finding.Location);
        Assert.DoesNotContain("Northwind", finding.Detail + finding.Location);   // a length and a path, never the text
        Assert.True(run.HasHiddenText(page.Id));
    }

    [Fact]
    public async Task WikiPages_LoseSiteNavigationButKeepTheArticleByline()
    {
        var document = await TestCorpus.ParseAsync("WIKI-0457", Ct);
        var text = string.Join('\n', Blocks(document).Select(b => b.Text));

        Assert.DoesNotContain("Tools: Pager", text);
        Assert.DoesNotContain("Exported by WikiExport", text);
        Assert.DoesNotContain("Recently updated", text);
        Assert.Contains("Last edited 2023-09-27", text);
        Assert.Equal("Legacy Carrier Onboarding", document.Title);
        Assert.Equal(new DateOnly(2023, 9, 27), document.SourceDate);
    }

    [Fact]
    public void Shingles_MeasureResemblance()
    {
        var a = NearDuplicates.Shingles("one two three four five six", 5);
        var b = NearDuplicates.Shingles("one two three four five seven", 5);
        Assert.Equal(2, a.Count);
        Assert.Equal(1.0 / 3, NearDuplicates.Jaccard(a, b), 6);
        Assert.Equal(0, NearDuplicates.Jaccard(a, []));
    }

    [Fact]
    public async Task PostmortemPdf_DropsRepeatedMarginsAndTakesHeadingsFromFontSize()
    {
        var document = await TestCorpus.ParseAsync("PM-2025-006", Ct);
        var text = string.Join('\n', Blocks(document).Select(b => b.Text));

        Assert.DoesNotContain("Contoso Logistics - Internal - Postmortem", text);
        Assert.DoesNotContain("Page 1 of 3", text);
        Assert.Equal("PM-2025-006: PaymentsGateway retry storm against Fabrikam payouts", document.Title);
        Assert.Contains(document.Sections, s => s.HeadingPath.SequenceEqual(["Root cause"]) && s.Blocks[0].Page == 2);
        Assert.Equal(new DateOnly(2025, 4, 16), document.SourceDate);
    }

    [Fact]
    public async Task ContractPdf_ReadsTheTwoColumnsInOrder()
    {
        var document = await TestCorpus.ParseAsync("CTR-NORTHWIND-2025", Ct);
        var clauses = Blocks(document).Where(b => b.Text.Length > 3 && char.IsDigit(b.Text[0]) && b.Text[1] == '.')
            .Select(b => b.Text[0]).ToList();
        Assert.Equal(['1', '2', '3', '4', '5', '6'], clauses);
        Assert.Equal(new DateOnly(2025, 2, 1), document.SourceDate);
    }

    [Fact]
    public void Builder_FailsClosedAndWarnsOnMissingDates()
    {
        var parsed = new ParseResult("t", null, [new Section([], [new Block(BlockKind.Paragraph, "x")])],
            new Dictionary<string, string>(), []);
        var (document, warnings) = new DocumentBuilder(new Dictionary<string, string>()).Build("postmortems/PM-2025-013.md", SourceFormat.Markdown, parsed);

        Assert.Equal("DOC-PM-2025-013", document.Id);
        Assert.Equal(DocumentBuilder.Restricted, document.AclGroup);
        Assert.Equal(["acl.missing", "date.missing"], warnings.Select(w => w.Code));
    }

    [Fact]
    public void Hash_IgnoresPagesButNotTextOrTheHiddenFlag()
    {
        static string Hash(Block block) =>
            DocumentBuilder.Hash(TextNormalizer.Normalize([new Section(["Root cause"], [block])], SourceFormat.Pdf));

        var plain = Hash(new Block(BlockKind.Paragraph, "café", Page: 1));
        Assert.Equal(plain, Hash(new Block(BlockKind.Paragraph, "café", Page: 7)));   // NFC before hashing; pages ignored
        Assert.NotEqual(plain, Hash(new Block(BlockKind.Paragraph, "café", Hidden: true)));
        Assert.NotEqual(plain, Hash(new Block(BlockKind.Paragraph, "cafe")));
    }

    [Fact]
    public async Task CorpusRun_ReconcilesAndMarksTheCopiedWikiPage()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var report = run.Report;

        Assert.True(report.Reconciled);
        Assert.Equal(TestCorpus.Files.Count, report.FilesRead);
        Assert.Equal(0, report.Failed);
        Assert.Equal(["DOC-CTR-FABRIKAM-2024", "DOC-CTR-NORTHWIND-2025", "DOC-PM-2025-009", "DOC-PM-2025-013", "DOC-PM-2025-017"],
            report.Documents.Where(d => d.AclGroup == DocumentBuilder.Restricted).Select(d => d.Id).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(report.Documents.SelectMany(d => d.Warnings),
            w => w.Code is "acl.missing" or "pdf.scanned-page" or "date.missing" or "html.boilerplate.suspect");

        var pair = Assert.Single(report.Duplicates);
        Assert.Equal(("DOC-WIKI-0205", "DOC-WIKI-0298"), (pair.Canonical, pair.Duplicate));
        Assert.True(pair.Jaccard >= 0.8);
        Assert.Equal("DOC-WIKI-0205", run.Documents.Single(d => d.Id == "DOC-WIKI-0298").Metadata[CorpusParser.DuplicateOfKey]);
        Assert.Equal(report.FilesRead - 1, run.Distinct.Count);
    }
}
