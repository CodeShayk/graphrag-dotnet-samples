using CommunityToolkit.VectorData.InMemory;
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;

namespace Contoso.Atlas.Tests.Baseline;

// Chapter 2: the vector-RAG baseline.
public sealed class BaselineTests
{
    private static readonly Tokenizer Tokenizer = TiktokenTokenizer.CreateForModel("gpt-4o");

    private static IOptions<AtlasOptions> Options(int size = 600, int overlap = 100) =>
        Microsoft.Extensions.Options.Options.Create(new AtlasOptions { Chunking = new ChunkingOptions { Size = size, Overlap = overlap } });

    private static string Template => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "prompts", "baseline-answer@v1.txt"));

    [Fact]
    public void AtlasOptions_BindFromTheAtlasSection_AndRejectOverlapNotSmallerThanSize()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Atlas:Models:Chat"] = "qwen3:8b",
            ["Atlas:Models:Embedding"] = "nomic-embed-text",
            ["Atlas:Chunking:Size"] = "100",
            ["Atlas:Chunking:Overlap"] = "100",
        }).Build();

        var services = new ServiceCollection();
        services.AddOptions<AtlasOptions>()
            .Bind(config.GetSection(AtlasOptions.SectionName))
            .Validate(o => o.Chunking.Overlap < o.Chunking.Size, "Atlas:Chunking:Overlap must be smaller than Size.");
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AtlasOptions>>().Value);
        Assert.Contains("Overlap must be smaller than Size", ex.Message);

        var defaults = new AtlasOptions();
        Assert.Equal(new Uri("http://localhost:11434"), defaults.Ollama.Endpoint);
        Assert.Equal((600, 100, 12000), (defaults.Chunking.Size, defaults.Chunking.Overlap, defaults.Search.Local.MaxTokens));
    }

    [Fact]
    public void Tokenizer_O200kEncodingDataIsAvailableAtRuntime()
    {
        Assert.True(Tokenizer.CountTokens("RefundWorker calls Fabrikam Payments directly.") > 0);
    }

    [Fact]
    public void NaiveChunker_CutsWindowsOfAtMostSizeTokens_ThatOverlapByAboutOverlapTokens()
    {
        var text = string.Join(' ', Enumerable.Range(0, 900).Select(i => $"word{i}"));
        var chunks = new NaiveChunker(Tokenizer, Options(size: 200, overlap: 40)).Split("DOC-ADR-0023", text).ToList();

        Assert.True(chunks.Count > 2);
        Assert.Equal(Enumerable.Range(0, chunks.Count).Select(i => $"DOC-ADR-0023#{i}"), chunks.Select(c => c.Id));
        Assert.All(chunks, c => Assert.InRange(c.TokenCount, 1, 200));
        Assert.All(chunks, c => Assert.Equal(Tokenizer.CountTokens(c.Text), c.TokenCount));
        Assert.EndsWith("word899", chunks[^1].Text);

        for (var i = 1; i < chunks.Count; i++)
        {
            // The next window starts inside the previous one, roughly `overlap` tokens before its end.
            var previous = chunks[i - 1].Text;
            var shared = SharedPrefixSuffix(previous, chunks[i].Text);
            Assert.InRange(Tokenizer.CountTokens(shared), 30, 45);
        }
    }

    [Fact]
    public void NaiveChunker_ShortDocumentIsOneChunk_AndEmptyDocumentNone()
    {
        var chunker = new NaiveChunker(Tokenizer, Options());
        var single = Assert.Single(chunker.Split("DOC-HO-2025-W11", "ROS flapping again, paged DW"));
        Assert.Equal("DOC-HO-2025-W11#0", single.Id);
        Assert.Empty(chunker.Split("DOC-EMPTY", ""));
    }

    [Fact]
    public async Task Indexer_PrefixesEveryChunk_AndEmbedsInBatchesOf32()
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = new FakeEmbeddingGenerator();
        var store = new InMemoryVectorStore();
        var chunks = Enumerable.Range(0, 70).Select(i => new BaselineChunk($"DOC-X#{i}", "DOC-X", i, $"text {i}", 2)).ToList();

        await new BaselineIndexer(store, embedder).IndexAsync(chunks, ct);

        Assert.Equal([32, 32, 6], embedder.BatchSizes);
        Assert.All(embedder.Inputs, input => Assert.StartsWith("search_document: ", input, StringComparison.Ordinal));
        var stored = await store.GetCollection<string, ChunkRecord>("chunks").GetAsync("DOC-X#69", cancellationToken: ct);
        Assert.NotNull(stored);
        Assert.Equal("text 69", stored.Text);
    }

    [Fact]
    public async Task Indexer_RefusesFewerEmbeddingsThanInputs()
    {
        var embedder = new FakeEmbeddingGenerator { DropFromEachBatch = 1 };
        var chunks = new[] { new BaselineChunk("DOC-X#0", "DOC-X", 0, "a", 1), new BaselineChunk("DOC-X#1", "DOC-X", 1, "b", 1) };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new BaselineIndexer(new InMemoryVectorStore(), embedder).IndexAsync(chunks, TestContext.Current.CancellationToken));
        Assert.Equal("Sent 2 inputs, received 1 embeddings.", ex.Message);
    }

    [Fact]
    public async Task Indexer_RefusesVectorsThatAreNot768Dimensional()
    {
        var chunks = new[] { new BaselineChunk("DOC-X#0", "DOC-X", 0, "a", 1) };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new BaselineIndexer(new InMemoryVectorStore(), new FakeEmbeddingGenerator(1024)).IndexAsync(chunks, TestContext.Current.CancellationToken));
        Assert.Equal("Embedding has 1024 dimensions; ChunkRecord expects 768.", ex.Message);
    }

    [Fact]
    public async Task Rag_RetrievesTopK_AssemblesThePrompt_AndFlagsUnsuppliedCitations()
    {
        var ct = TestContext.Current.CancellationToken;
        var (rag, embedder, chat) = await BuildAsync(reply: (messages, _) => FakeChatClient.Text(
            "PaymentsGateway calls Fabrikam Payments [DOC-ADR-0023#0]. RefundWorker does too [DOC-RB-refund-worker#0, DOC-RB-invented#3].",
            inputTokens: 300, outputTokens: 30), ct);

        var entry = await rag.AskAsync("Q1", "Which services call Fabrikam Payments?", 2, ct);

        Assert.Contains("search_query: Which services call Fabrikam Payments?", embedder.Inputs);
        Assert.Equal(2, entry.Retrieved.Count);
        Assert.All(entry.Retrieved, r => Assert.NotNull(r.Score));

        var (messages, options) = Assert.Single(chat.Calls);
        var prompt = Assert.Single(messages).Text;
        Assert.Contains($"[{entry.Retrieved[0].ChunkId}]\n", prompt);
        Assert.EndsWith("Question: Which services call Fabrikam Payments?\n", prompt.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("{{", prompt);
        Assert.StartsWith("prompt: baseline-answer@v1", prompt, StringComparison.Ordinal);   // the whole file is sent
        Assert.Equal(Tokenizer.CountTokens(prompt), entry.EstimatedPromptTokens);

        Assert.Equal(0f, options!.Temperature);
        Assert.Equal(false, options.AdditionalProperties!["think"]);
        Assert.Equal(16384, options.AdditionalProperties["num_ctx"]);          // Chapter 3: explicit context, same as atlas-qwen3-16k

        Assert.Equal(["DOC-ADR-0023#0", "DOC-RB-refund-worker#0", "DOC-RB-invented#3"], entry.CitedIds);
        Assert.Contains("DOC-RB-invented#3", entry.UnsuppliedCitations);
        Assert.Equal((300L, 30L), (entry.InputTokenCount, entry.OutputTokenCount));
    }

    [Fact]
    public void CitationPattern_FindsSeveralIdsInOneBracket_LowercaseAndBareIds()
    {
        var cited = BaselineRag.FindCitations(
            "Two at once [DOC-ADR-0023#2, DOC-RB-refund-worker#0]. Bare DOC-WIKI-0088#1 too. Not ADR-0051 or DOC-ADR-0051.");
        Assert.Equal(["DOC-ADR-0023#2", "DOC-RB-refund-worker#0", "DOC-WIKI-0088#1"], cited);
    }

    [Fact]
    public void Summary_FlagsLowSeenRatiosAndMissingCounts()
    {
        static BaselineLogEntry Entry(int estimated, long? seen) => new("Q1", 20, "q",
            [new("DOC-A#0", "DOC-A", 0.9), new("DOC-A#1", "DOC-A", 0.8), new("DOC-B#0", "DOC-B", 0.7)],
            estimated, seen, 10, 5, "a", [], ["DOC-Z#9"]);

        var truncated = BaselineLogSummary.Summarize(Entry(12000, 4090));
        Assert.True(truncated.PossiblyTruncated);
        Assert.Equal(0.34, truncated.SeenRatio!.Value, 2);
        Assert.Equal(2, truncated.DistinctDocuments);
        Assert.Equal(1, truncated.UnsuppliedCitations);

        Assert.False(BaselineLogSummary.Summarize(Entry(3000, 3150)).PossiblyTruncated);   // tokenizer mismatch only
        Assert.True(BaselineLogSummary.Summarize(Entry(3000, null)).PossiblyTruncated);    // no count is no evidence
        Assert.Null(BaselineLogSummary.Summarize(Entry(3000, null)).SeenRatio);
    }

    [Fact]
    public async Task BaselineLog_RoundTripsTheHeaderAndEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"atlas-baseline-{Guid.NewGuid():N}.jsonl");
        try
        {
            var header = new BaselineLogHeader("qwen3:8b", "500a1f067a9f", "nomic-embed-text", "0a109f422b47", "0.40.15", 4096,
                0f, null, "o200k", "atlas-dev-01", "atlas-corpus-v1.0", 600, 100, 20, DateTimeOffset.UnixEpoch);
            BaselineLogEntry[] entries = [new("Q1", 20, "q", [new("DOC-A#0", "DOC-A", 0.5)], 12000, 4090, 12, 900, "a", ["DOC-A#0"], [])];

            await BaselineLog.WriteAsync(path, header, entries, ct);
            var (readHeader, readEntries) = await BaselineLog.ReadAsync(path, ct);

            Assert.Equal(header, readHeader);
            var entry = Assert.Single(readEntries);
            Assert.Equal(entries[0].Question, entry.Question);
            Assert.Equal(entries[0].Retrieved, entry.Retrieved);
            Assert.Equal(entries[0].CitedIds, entry.CitedIds);
            Assert.Equal(4090, entry.InputTokenCount);
            Assert.Equal("baseline-k20.jsonl", BaselineLog.FileName(20));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnswerPrompt_OpensWithItsVersionLine_AndHasPlaceholdersAndTheRefusalPhrase()
    {
        var template = Template.ReplaceLineEndings("\n");
        Assert.StartsWith("prompt: baseline-answer@v1\n\nYou are Contoso Atlas", template, StringComparison.Ordinal);
        Assert.Contains("{{excerpts}}", template);
        Assert.Contains("{{question}}", template);
        Assert.Contains("\"not found in the indexed documents\"", template);
    }

    private static async Task<(BaselineRag Rag, FakeEmbeddingGenerator Embedder, FakeChatClient Chat)> BuildAsync(
        Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> reply, CancellationToken ct)
    {
        var embedder = new FakeEmbeddingGenerator();
        var store = new InMemoryVectorStore();
        var chunks = new[]
        {
            new BaselineChunk("DOC-ADR-0023#0", "DOC-ADR-0023", 0, "PaymentsGateway calls Fabrikam Payments directly.", 7),
            new BaselineChunk("DOC-RB-refund-worker#0", "DOC-RB-refund-worker", 0, "RefundWorker calls Fabrikam Payments directly for payouts.", 9),
            new BaselineChunk("DOC-WIKI-0088#0", "DOC-WIKI-0088", 0, "BillingService depends on PaymentsGateway for card charges.", 9),
        };
        await new BaselineIndexer(store, embedder).IndexAsync(chunks, ct);
        var chat = new FakeChatClient(reply);
        return (new BaselineRag(store, embedder, chat, Tokenizer, Template), embedder, chat);
    }

    private static string SharedPrefixSuffix(string previous, string next)
    {
        for (var length = Math.Min(previous.Length, next.Length); length > 0; length--)
        {
            if (previous.EndsWith(next[..length], StringComparison.Ordinal)) return next[..length];
        }
        return "";
    }
}
