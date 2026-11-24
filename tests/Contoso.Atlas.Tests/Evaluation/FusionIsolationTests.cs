using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Hybrid;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Labs.Chapter18;
using Contoso.Atlas.Tests.Fakes;
using Contoso.Atlas.Tests.Search;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using NeighbourhoodExpander = Contoso.Atlas.Core.Search.Local.NeighbourhoodExpander;

namespace Contoso.Atlas.Tests.Evaluation;

// Chapter 18: the local-unfused configuration (Atlas:Search:Hybrid:Enabled), and the answering cache counters the run
// record keeps.
public sealed class FusionIsolationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));
    private static readonly AliasTable Aliases = AliasTable.Load(Path.Combine(TestCorpus.Root, "aliases.json"));

    private static LocalSearch Local(InMemoryGraphStore store, bool enabled)
    {
        var embedder = new FakeEmbeddingGenerator();
        var index = SearchWorld.Vectors(store, embedder);
        var atlas = Options.Create(new AtlasOptions());
        var prompt = LocalPrompt.Load(Path.Combine(AppContext.BaseDirectory, "prompts"), new DateOnly(2026, 3, 2));
        var seeds = new SeedFinder(embedder, new EmbeddingInputs(Counter, Options.Create(new EmbeddingOptions())), index, Aliases,
            new EmbeddingOptions().Space, atlas, NullLogger<SeedFinder>.Instance);
        return new LocalSearch(seeds, new NeighbourhoodExpander(store, atlas), store, index, new LocalContextBuilder(Counter), prompt,
            new LocalAnswerer(new FakeChatClient(), new TruncationProbe(Options.Create(new TruncationProbeOptions())), Counter, prompt, atlas),
            Counter, atlas, new HybridRetriever(store, index, Options.Create(new HybridSearchOptions { Enabled = enabled }), NullLogger<HybridRetriever>.Instance));
    }

    [Fact]
    public async Task HybridEnabledFalse_KeepsChapter14sRanking_WithNoKeywordLeg()
    {
        var store = SearchWorld.Store();
        var off = await Local(store, enabled: false).PrepareAsync("What did ADR-0023 decide about PaymentsGateway?", Core.Search.Local.AccessScopes.Operator, Ct);
        Assert.Null(off.Candidates.Fusion);
        Assert.Empty(store.KeywordQueries);
        var on = await Local(store, enabled: true).PrepareAsync("What did ADR-0023 decide about PaymentsGateway?", Core.Search.Local.AccessScopes.Operator, Ct);
        Assert.NotNull(on.Candidates.Fusion);
    }

    [Fact]
    public async Task Suppress_TurnsFusionOffForOneQuestionOnly()
    {
        var store = SearchWorld.Store();
        var local = Local(store, enabled: true);
        using (HybridRetriever.Suppress())
            Assert.Null((await local.PrepareAsync("What did ADR-0023 decide?", Core.Search.Local.AccessScopes.Operator, Ct)).Candidates.Fusion);
        Assert.NotNull((await local.PrepareAsync("What did ADR-0023 decide?", Core.Search.Local.AccessScopes.Operator, Ct)).Candidates.Fusion);
    }

    [Fact]
    public void Lab_AcceptsLocalUnfused_AsLocalSearchWithoutFusion()
    {
        Assert.Equal(["vector", "local", "local-unfused", "routed"], EvalLab.ParseConfigs("vector,local,local-unfused,routed"));
        Assert.Equal("local", EvalLab.ModeFor("local-unfused"));
        Assert.True(EvalLab.Unfused("local-unfused"));
        Assert.False(EvalLab.Unfused("local"));
    }

    [Fact]
    public async Task CacheCounters_CountLookupsOutsideAndMissesInside()
    {
        var counters = new CacheCounters();
        var model = new FakeChatClient((_, _) => FakeChatClient.Text("ok", 10));
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        IChatClient client = new CacheCountingChatClient(
            new DistributedCachingChatClient(new CacheCountingChatClient(model, counters, "answering", inside: true), cache),
            counters, "answering", inside: false);
        await client.GetResponseAsync("same question", new ChatOptions { Seed = 42 }, Ct);
        await client.GetResponseAsync("same question", new ChatOptions { Seed = 42 }, Ct);
        await client.GetResponseAsync("same question", new ChatOptions { Seed = 7 }, Ct);   // a new seed misses
        Assert.Equal((1L, 2L), counters.For("answering"));
        Assert.Equal(2, model.CallCount);
        Assert.Equal((0L, 0L), counters.For("judge"));
    }
}
