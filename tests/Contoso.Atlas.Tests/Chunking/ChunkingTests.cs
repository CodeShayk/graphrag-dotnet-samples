using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter06;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;

namespace Contoso.Atlas.Tests.Chunking;

// Chapter 6: text units, stable ids, structure-aware packing, the table check and the mismatch lab.
public sealed class ChunkingTests
{
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StructureAwareChunker Chunker(int size = 600, int overlap = 100) =>
        new(Counter, Options.Create(new AtlasOptions { Chunking = { Size = size, Overlap = overlap } }));

    private static Document Doc(string id, string acl, params Section[] sections) =>
        new(id, "x", SourceFormat.Markdown, "Test doc", null, acl, "h", sections, new Dictionary<string, string>());

    private static string Sentences(string prefix, int count) =>
        string.Join(' ', Enumerable.Range(1, count).Select(i => $"{prefix} sentence number {i} says something about RefundWorker."));

    [Fact]
    public void TextUnitId_HashesDocumentIndexAndContent()
    {
        var hash = TextUnitId.ContentHash("row: a=b");
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"DOC-X:3:{hash}")))[..16];
        Assert.Equal(expected, TextUnitId.Create("DOC-X", 3, hash));
        Assert.Matches("^[0-9a-f]{16}$", expected);
        Assert.NotEqual(expected, TextUnitId.Create("DOC-Y", 3, hash));     // same text in another document
        Assert.NotEqual(expected, TextUnitId.Create("DOC-X", 4, hash));     // same text later in the document
    }

    [Fact]
    public void UnitText_SplitsTheContextLineFromTheBody()
    {
        Assert.Equal("RefundWorker runbook: Dependencies", UnitText.FormatContextLine("RefundWorker runbook", ["Dependencies"]));
        Assert.Equal("Title", UnitText.FormatContextLine("Title", []));
        const string text = "RefundWorker runbook: Dependencies\n\nrow: Service=RefundWorker\n\nMore.";
        Assert.Equal("RefundWorker runbook: Dependencies", UnitText.ContextLine(text));
        Assert.Equal("row: Service=RefundWorker\n\nMore.", UnitText.Body(text));
    }

    [Fact]
    public async Task RefundWorkerRunbook_KeepsTheDependencyTableWholeWithProvenance()
    {
        var document = await TestCorpus.ParseAsync("RB-refund-worker", Ct);
        var units = Chunker().Chunk(document);
        var again = Chunker().Chunk(document);

        var unit = Assert.Single(units, u => u.Text.Contains("Dependency=Fabrikam Payments"));
        Assert.Contains("row: Service=RefundWorker; Dependency=Fabrikam Payments; Type=direct", unit.Text.Split('\n'));
        Assert.Equal("RefundWorker runbook", UnitText.ContextLine(units[0].Text));
        Assert.Contains("Dependencies", unit.SectionPaths);
        Assert.Equal(("DOC-RB-refund-worker", "eng-all", "chunker@v1"), (unit.DocumentId, unit.AclGroup, unit.ChunkerVersion));
        Assert.Equal(Counter.Count(unit.Text), unit.TokenCount);
        Assert.Equal(TextUnitId.ContentHash(unit.Text), unit.ContentHash);
        Assert.Equal(units.Select(u => u.Id), again.Select(u => u.Id));     // stable across runs
    }

    [Fact]
    public void LongProse_SplitsBetweenSentencesAndCarriesOverlapOnlyThere()
    {
        var document = Doc("DOC-T", "eng-all",
            new Section(["Rollback"], [new Block(BlockKind.Paragraph, Sentences("Rollback", 30))]),
            new Section(["Escalation"], [new Block(BlockKind.Paragraph, "Page the on-call.")]));
        var units = Chunker(size: 120, overlap: 30).Chunk(document);

        Assert.True(units.Count >= 3);
        Assert.All(units, u => Assert.StartsWith("Test doc: ", u.Text, StringComparison.Ordinal));
        Assert.Equal(0, units[0].OverlapTokens);
        var continued = units.Where(u => u.SectionPaths.SequenceEqual(["Rollback"])).Skip(1).ToList();
        Assert.NotEmpty(continued);
        Assert.All(continued, u => Assert.InRange(u.OverlapTokens, 1, 30));
        Assert.All(units, u => Assert.DoesNotContain("\n\n\n\n", u.Text));     // no empty pieces
        Assert.All(units.SkipLast(1), u => Assert.EndsWith(".", u.Text, StringComparison.Ordinal)); // cuts fall between sentences
    }

    [Fact]
    public void WholeParagraphsAndSections_StartClean()
    {
        var document = Doc("DOC-T", "eng-all",
            new Section(["A"], [new Block(BlockKind.Paragraph, Sentences("First", 7)), new Block(BlockKind.Paragraph, Sentences("Second", 7))]),
            new Section(["B"], [new Block(BlockKind.Paragraph, Sentences("Third", 7))]));
        var units = Chunker(size: 120, overlap: 30).Chunk(document);

        Assert.Equal(3, units.Count);
        Assert.All(units, u => Assert.Equal(0, u.OverlapTokens));
    }

    [Fact]
    public void OversizedTable_SplitsOnlyBetweenRows()
    {
        var rows = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"row: Service=Svc{i}; Dependency=Vendor{i}; Type=direct"));
        var document = Doc("DOC-T", "eng-all", new Section(["Dependencies"], [new Block(BlockKind.Table, rows)]));
        var units = Chunker(size: 150, overlap: 30).Chunk(document);

        Assert.True(units.Count > 1);
        var unitRows = units.SelectMany(u => UnitText.Body(u.Text).Split('\n')).ToList();
        Assert.Equal(rows.Split('\n'), unitRows);                             // every row once, none cut, in order
        Assert.All(units, u => Assert.Equal(0, u.OverlapTokens));
    }

    [Fact]
    public void Table_ThatDoesNotFitTheCurrentUnitStartsAFreshOne()
    {
        var table = string.Join('\n', Enumerable.Range(1, 6).Select(i => $"row: Service=Svc{i}; Dependency=Vendor{i}; Type=direct"));
        var document = Doc("DOC-T", "eng-all", new Section([],
            [new Block(BlockKind.Paragraph, Sentences("Intro", 4)), new Block(BlockKind.Table, table)]));
        var units = Chunker(size: 150, overlap: 30).Chunk(document);

        Assert.Single(units, u => u.Text.Contains(table));
    }

    [Fact]
    public void Section_ThatFitsAFreshUnitIsNotSplitAcrossTwo()
    {
        var document = Doc("DOC-ADR", "eng-all",
            new Section(["Context"], [new Block(BlockKind.Paragraph, Sentences("Context", 10))]),
            new Section(["Decision"], [new Block(BlockKind.Paragraph, Sentences("Decision", 3)), new Block(BlockKind.Paragraph, Sentences("More", 2))]));
        var units = Chunker(size: 160, overlap: 30).Chunk(document);

        var decision = Assert.Single(units, u => u.SectionPaths.Contains("Decision"));
        Assert.Contains("More sentence number 2", decision.Text);
        Assert.StartsWith("Test doc: Decision", decision.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Units_NeverCrossADocumentAndInheritItsAclGroup()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var chunker = Chunker(size: 200, overlap: 40);
        foreach (var document in run.Distinct)
        {
            var units = chunker.Chunk(document);
            Assert.All(units, u => Assert.Equal((document.Id, document.AclGroup), (u.DocumentId, u.AclGroup)));
            Assert.Equal(Enumerable.Range(0, units.Count), units.Select(u => u.ChunkIndex));
        }
    }

    [Fact]
    public async Task SlaTableUnit_SpansThePagesTheTableCrosses()
    {
        var document = await TestCorpus.ParseAsync("CTR-FABRIKAM-2024", Ct);
        var unit = Assert.Single(Chunker(size: 150, overlap: 30).Chunk(document), u => u.Text.Contains("Credit cap"));
        Assert.Equal((2, 3), (unit.FirstPage, unit.LastPage));
        Assert.Equal("fin-eng-restricted", unit.AclGroup);
    }

    [Fact]
    public async Task CorpusAtSixHundred_KeepsEveryRunbookDependencyTableWhole()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var units = run.Distinct.SelectMany(Chunker().Chunk).ToList();
        var checks = ChunkLab.CheckDependencyTables(run.Distinct, units);

        Assert.Equal(5, checks.Count);
        Assert.All(checks, c => Assert.True(c.Whole, c.DocumentId));
        Assert.All(ChunkLab.Q1Tables, id => Assert.Contains(checks, c => c.DocumentId == id));
        Assert.All(units, u => Assert.True(u.TokenCount <= 600));
    }

    [Fact]
    public void TableCheck_FailsWhenATableIsSplitOrARowIsCut()
    {
        var table = "row: Service=A; Dependency=B; Type=direct\nrow: Service=A; Dependency=C; Type=async";
        var document = Doc("DOC-RB-x", "eng-all", new Section(["Dependencies"], [new Block(BlockKind.Table, table)]));
        TextUnit Unit(int index, string body) => new($"u{index}", "DOC-RB-x", index, "ctx\n\n" + body, "h", 1, 0, [], null, null, "eng-all", "v");

        var split = ChunkLab.CheckDependencyTables([document], [Unit(0, table.Split('\n')[0]), Unit(1, table.Split('\n')[1])]);
        Assert.False(Assert.Single(split).Whole);
        var cut = ChunkLab.CheckDependencyTables([document], [Unit(0, table + "\nrow: Service=A; Dependency=")]);
        Assert.False(Assert.Single(cut).Whole);
        Assert.True(Assert.Single(ChunkLab.CheckDependencyTables([document], [Unit(0, table)])).Whole);
    }

    [Fact]
    public async Task Sample_IsSeededAndCoversEveryDocumentType()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var units = run.Distinct.SelectMany(Chunker().Chunk).ToList();

        var sample = LabUnits.Sample(units, 50, 42);
        Assert.Equal(Math.Min(50, units.Count), sample.Count);
        Assert.Equal(sample.Select(u => u.Id), LabUnits.Sample(units, 50, 42).Select(u => u.Id));
        Assert.Equal(LabCorpus.Types, sample.Select(u => LabCorpus.TypeOf(u.DocumentId)).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(sample.Count, sample.Select(u => u.Id).Distinct().Count());
    }

    [Fact]
    public void TextUnit_SerializesInCamelCase()
    {
        var unit = new TextUnit("e1b04c7a9d2f3865", "DOC-RB-refund-worker", 0, "t", "h", 431, 0, ["Dependencies"], null, null, "eng-all", "chunker@v1");
        var json = JsonSerializer.Serialize(unit, LabCorpus.Json);
        Assert.Contains("\"documentId\": \"DOC-RB-refund-worker\"", json);
        Assert.Contains("\"chunkerVersion\": \"chunker@v1\"", json);
        Assert.Contains("\"sectionPaths\": [", json);
    }

    [Fact]
    public async Task MismatchLab_SubtractsTheTemplateOverheadAndAsksForOneToken()
    {
        // The fake "model" counts 1.25 tokens per tiktoken token plus a 9-token chat template.
        var chat = new FakeChatClient((messages, _) =>
            FakeChatClient.Text("x", inputTokens: (long)Math.Round(Counter.Count(messages[0].Text) * 1.25) + 9));
        var unit = new TextUnit("u1", "DOC-A", 0, Sentences("Unit", 8), "h", 0, 0, [], null, null, "eng-all", "v");
        unit = unit with { TokenCount = Counter.Count(unit.Text) };

        var rows = await new MismatchLab(chat, Counter).RunAsync([unit], Ct);

        var row = Assert.Single(rows);
        Assert.InRange(row.Ratio, 1.2, 1.3);
        Assert.Equal(2, chat.CallCount);                                     // "ok" for the overhead, then the unit
        Assert.All(chat.Calls, c => Assert.Equal(1, c.Options?.MaxOutputTokens));
        var summary = MismatchCommand.Summarize([("Runbook", row)]);
        Assert.Equal(["Runbook", "All"], summary.Select(s => s.Type));
    }

    [Fact]
    public async Task UncachedClient_SendsEveryCallWithTheExtractionOptions()
    {
        var values = new Dictionary<string, string?>
        {
            ["Atlas:Ollama:Endpoint"] = "http://localhost:11434",
            ["Atlas:Models:Embedding"] = "nomic-embed-text",
            ["Atlas:Models:ExtractionModel"] = "atlas-qwen3-8k",
            ["Atlas:Llm:extraction:NumCtx"] = "8192",
            ["Atlas:Llm:extraction:Timeout"] = "00:05:00",
            ["Atlas:Llm:extraction:Digest"] = "500a1f067a9f",
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var ollama = new FakeOllamaHandler();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddLogging();
        services.AddAtlasLlm(config);
        services.AddAtlasUncachedChatClient("extraction");
        services.AddHttpClient("ollama").ConfigurePrimaryHttpMessageHandler(() => ollama);
        await using var provider = services.BuildServiceProvider();

        var uncached = provider.GetRequiredKeyedService<IChatClient>("extraction-uncached");
        await uncached.GetResponseAsync("ok", cancellationToken: Ct);
        await uncached.GetResponseAsync("ok", cancellationToken: Ct);

        Assert.Equal(2, ollama.ChatRequests.Count);                          // nothing replayed from a cache
        Assert.All(ollama.ChatRequests, r => Assert.Equal(8192, r["options"]!["num_ctx"]!.GetValue<int>()));
        Assert.All(ollama.ChatRequests, r => Assert.False(r["think"]!.GetValue<bool>()));
    }
}
