using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Contoso.Atlas.Labs.Chapter14;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using static Contoso.Atlas.Tests.Search.SearchWorld;
using NeighbourhoodExpander = Contoso.Atlas.Core.Search.Local.NeighbourhoodExpander;

namespace Contoso.Atlas.Tests.Search;

// Chapter 14: alias candidates, seeds, the capped hop and ranker, two hops with pinned owners, the budget, the context
// fill order, the answer prompt, citation resolution, access rules and the lab's Q1 checks.
public sealed class LocalSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));
    private static readonly string PromptsDirectory = Path.Combine(AppContext.BaseDirectory, "prompts");
    private static readonly AliasTable Aliases = AliasTable.Load(Path.Combine(TestCorpus.Root, "aliases.json"));

    private static IOptions<AtlasOptions> Atlas(Action<LocalSearchOptions>? change = null)
    {
        var o = new AtlasOptions();
        change?.Invoke(o.Search.Local);
        return Options.Create(o);
    }

    // ---------------------------------------------------------------- AliasTable.CandidatesIn

    [Fact]
    public void Aliases_RosYieldsBothMeanings_WholeTokenRunsMatch_AndCapitalAliasesNeedCapitals()
    {
        Assert.Equal(["service:route-optimizer", "service:return-order-service"],
            Aliases.CandidatesIn("Is ROS the same as RouteOptimizer, and what incidents has it had?").Select(c => c.EntityId));
        Assert.Empty(Aliases.CandidatesIn("the ros of the garden"));
        foreach (var q in new[] { "Is Route-Opt down?", "is route opt down", "Route Optimization Service status" })
            Assert.Equal("service:route-optimizer", Assert.Single(Aliases.CandidatesIn(q)).EntityId);
        Assert.Empty(Aliases.CandidatesIn("Where are the shipment trackers?"));   // whole tokens only
        Assert.Equal("person:dana-whitfield", Assert.Single(Aliases.CandidatesIn("paged DW about it")).EntityId);
        Assert.Empty(Aliases.CandidatesIn("the dw team"));
    }

    // ---------------------------------------------------------------- Listing 14.1

    private static SeedFinder Seeds(InMemoryVectorIndex index, FakeEmbeddingGenerator embedder, IOptions<AtlasOptions>? options = null) =>
        new(embedder, new EmbeddingInputs(Counter, Options.Create(new EmbeddingOptions())), index, Aliases,
            new EmbeddingOptions().Space, options ?? Atlas(), NullLogger<SeedFinder>.Instance);

    [Fact]
    public async Task SeedFinder_EmbedsWithTheQueryPrefix_AddsAliasSeedsOnTopOfTheVectorSeeds()
    {
        var store = Store();
        var embedder = new FakeEmbeddingGenerator();
        var index = Vectors(store, embedder);
        var result = await Seeds(index, embedder, Atlas(o => o.TopKEntities = 3)).FindAsync("Is ROS the same as Fabrikam Payments?", Ct);

        Assert.StartsWith(EmbeddingInputs.QueryPrefix, Assert.Single(embedder.Inputs));
        Assert.Equal(["alias:ROS", "alias:ROS"], result.Seeds.Take(2).Select(s => s.Via));
        Assert.Equal(3, result.Seeds.Count(s => s.Via == "vector"));             // the ten (here three) still come
        Assert.Contains(result.Seeds, s => s.EntityId == Fabrikam);
        Assert.True(result.Similarity.Count > result.Seeds.Count(s => s.Via == "vector"));   // the pool ranks edges later
    }

    [Fact]
    public async Task SeedFinder_RefusesToSearchVectorsFromAnotherSpace()
    {
        var store = Store();
        var embedder = new FakeEmbeddingGenerator();
        var index = Vectors(store, embedder);
        index.Spaces = ["nomic-embed-text@old/768/nomic-task-v1"];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Seeds(index, embedder).FindAsync("Fabrikam", Ct));
        Assert.Contains("re-embed", error.Message);
        Assert.Empty(embedder.Inputs);                                         // the guard runs before any embedding
    }

    // ---------------------------------------------------------------- Listings 14.4 and 14.5

    private static SeedResult Seeded(IReadOnlyDictionary<string, double> similarity, params string[] seeds) =>
        new([.. seeds.Select(s => new SeedEntity(s, similarity.GetValueOrDefault(s), "vector"))], similarity);

    [Fact]
    public void Ranker_PinsServiceOwners_PutsInNetworkFirst_AndCapsEachExpandingEntity()
    {
        var store = Store();
        var similarity = new Dictionary<string, double> { [Billing] = 0.6, [Carrier] = 0.5, [Fabrikam] = 0.9 };
        var fetched = store.Relationships.Where(r => r.SourceId == Gateway || r.TargetId == Gateway)
            .Select(r => new FetchedEdge(Gateway, r.SourceId == Gateway ? r.TargetId : r.SourceId, r)).ToList();

        var kept = NeighbourhoodRanker.CapPerEntity(fetched, similarity, new HashSet<string> { Gateway, Fabrikam }, cap: 3);
        Assert.Equal(["OWNS", "LEADS"], kept.Where(k => k.Pinned).Select(k => k.Relationship.Kind));   // beyond the cap
        var ranked = kept.Where(k => !k.Pinned).ToList();
        Assert.Equal(3, ranked.Count);
        Assert.True(ranked[0].InNetwork);                                       // Gateway -> Fabrikam, both seeds
        Assert.Equal([Billing, Carrier], ranked.Skip(1).Select(k => k.Relationship.SourceId));   // similarity beats weight 20
        Assert.Equal(0.6 * Math.Log(1 + 5), ranked[1].Score, 6);
    }

    [Fact]
    public void Ranker_WithoutSimilarity_TheHubCapDropsTheDependencyEdges()
    {
        var store = Store();
        var fetched = store.Relationships.Where(r => r.Kind == "" && (r.SourceId == Gateway || r.TargetId == Gateway))
            .Select(r => new FetchedEdge(Gateway, r.SourceId == Gateway ? r.TargetId : r.SourceId, r)).ToList();
        var kept = NeighbourhoodRanker.CapPerEntity(fetched, new Dictionary<string, double>(), new HashSet<string>(), cap: 10);
        Assert.DoesNotContain(kept, k => k.Relationship.SourceId is Billing or Carrier);   // the trap of Figure 14.1
    }

    [Fact]
    public async Task Expander_TwoHopsReachTheTransitiveServices_ThenFetchTheirOwnersPinnedOnly()
    {
        var store = Store();
        var similarity = new Dictionary<string, double> { [Fabrikam] = 0.9, [Gateway] = 0.7, [Refund] = 0.6, [Billing] = 0.5, [Carrier] = 0.5 };
        var expander = new NeighbourhoodExpander(store, Atlas());
        var kept = await expander.ExpandAsync(Seeded(similarity, Fabrikam), Ct);

        Assert.Equal(3, store.Hops.Count);
        Assert.Equal([Fabrikam], store.Hops[0].Frontier);
        Assert.False(store.Hops[1].PinnedOnly);
        Assert.True(store.Hops[2].PinnedOnly);                                  // services reached on the last hop
        Assert.Contains(Billing, store.Hops[2].Frontier);
        Assert.Contains(kept, k => k.Relationship.SourceId == Billing && k.Relationship.TargetId == Gateway);
        Assert.Contains(kept, k => k.Relationship.SourceId == Carrier && k.Relationship.TargetId == Gateway);
        Assert.Contains(kept, k => k.Relationship is { Kind: "OWNS", TargetId: Billing });
        Assert.Contains(kept, k => k.Relationship is { Kind: "OWNS", TargetId: Carrier });
        Assert.True(kept.TakeWhile(k => k.Pinned).Any());                       // pinned rows lead the list
    }

    [Fact]
    public void HopStatements_AreListings142And143()
    {
        Assert.Contains("collect({r: r, n: n})[0..$fetchPerEntity] AS kept", Neo4jGraphStore.NeighbourhoodHopCypher);
        Assert.Contains("CASE WHEN fromId STARTS WITH 'service:' AND r.kind IN $pinnedKinds THEN 0 ELSE 1 END", Neo4jGraphStore.NeighbourhoodHopCypher);
        Assert.Contains("WHERE r.kind IN $pinnedKinds", Neo4jGraphStore.PinnedOnlyHopCypher);
        Assert.DoesNotContain("WHERE r.kind IN $pinnedKinds", Neo4jGraphStore.NeighbourhoodHopCypher);
        Assert.Contains("WHERE e.rn <= @fetch_per_entity OR (e.from_id LIKE 'service:%' AND e.kind = ANY(@pinned_kinds));", PostgresGraphStore.NeighbourhoodHopSql);
        Assert.Contains("row_number() OVER (PARTITION BY f.from_id", PostgresGraphStore.NeighbourhoodHopSql);
    }

    // ---------------------------------------------------------------- Listing 14.6 and Table 14.1

    [Fact]
    public void Budget_FollowsTable141()
    {
        var o = new LocalSearchOptions();
        Assert.Equal(new LocalBudget(11233, 5616, 1684, 3933), LocalBudget.For(o, 16384, 1.3, 600));
        Assert.Equal(new LocalBudget(12000, 6000, 1800, 4200), LocalBudget.For(o, 16384, 1.2, 600));
        Assert.Throws<InvalidOperationException>(() => LocalBudget.For(new LocalSearchOptions { TextUnitProp = 0.6, CommunityProp = 0.5 }, 16384, 1.3, 600));
    }

    [Fact]
    public void Options_ABadSplitStopsTheHostAtStartup()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Atlas:Search:Local:TextUnitProp"] = "0.6", ["Atlas:Search:Local:CommunityProp"] = "0.5",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddAtlasLocalSearch(config, PromptsDirectory, Path.Combine(TestCorpus.Root, "aliases.json"));
        using var provider = services.BuildServiceProvider();
        Assert.ThrowsAny<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
    }

    // ---------------------------------------------------------------- the context (Section 14.2's fill order)

    private static LocalCandidates Candidates(InMemoryGraphStore store, IReadOnlyList<RankedEdge> edges, params string[] seeds)
    {
        var ids = seeds.Concat(edges.SelectMany(e => new[] { e.Relationship.SourceId, e.Relationship.TargetId })).ToHashSet();
        var units = store.Units.Where(u => u.AclGroup == "eng-all").ToList();
        return new LocalCandidates(Seeded(new Dictionary<string, double>(), seeds), edges,
            store.Entities.Where(e => ids.Contains(e.Id)).ToDictionary(e => e.Id), units, [store.Reports[1]], 0);
    }

    private static IReadOnlyList<RankedEdge> Edges(InMemoryGraphStore store) =>
    [
        new(store.Relationships.Single(r => r.Kind == "OWNS" && r.TargetId == Billing), true, false, 0),
        new(store.Relationships.Single(r => r.Kind == "OWNS" && r.TargetId == Refund && r.ValidTo is null), true, false, 0),
        new(store.Relationships.Single(r => r.SourceId == Gateway && r.TargetId == Fabrikam), false, true, 2),
        new(store.Relationships.Single(r => r.SourceId == Billing), false, false, 1),
    ];

    [Fact]
    public void Context_FillsPinnedRowsThenEntitiesThenRankedRelationships_AndOrdersExcerptsLast()
    {
        var store = Store();
        var context = new LocalContextBuilder(Counter).Build(Candidates(store, Edges(store), Fabrikam), new LocalBudget(6000, 3000, 900, 2100));
        var text = context.Text;

        Assert.True(text.IndexOf("Entities", StringComparison.Ordinal) < text.IndexOf("Relationships", StringComparison.Ordinal));
        Assert.True(text.IndexOf("Reports", StringComparison.Ordinal) < text.IndexOf("Sources", StringComparison.Ordinal));
        Assert.Contains("R1 | Finance Engineering -> BillingService | OWNS from unknown, open |", text);
        Assert.Contains("R2 | Finance Engineering -> RefundWorker | OWNS from 2025-07-01, open |", text);
        Assert.Contains("R3 | PaymentsGateway -> Fabrikam Payments |", text);
        Assert.StartsWith("Entities\nE1 | Fabrikam Payments | VENDOR |", text);
        Assert.Contains("C1 | Fabrikam dependency |", text);
        Assert.Equal("DOC-WIKI-0412", Assert.Single(context.UnitsFor("R1")).DocumentId);
        Assert.Equal("DOC-ADR-0023", Assert.Single(context.UnitsFor("S1")).DocumentId);
        Assert.Empty(context.UnitsFor("E1"));
        Assert.Empty(context.UnitsFor("C1"));
    }

    [Fact]
    public void Context_AShareThatFillsStopsThere_AndLeftoversPassToTextUnits()
    {
        var store = Store();
        var tight = new LocalContextBuilder(Counter).Build(Candidates(store, Edges(store), Fabrikam), new LocalBudget(400, 200, 0, 10));
        Assert.Equal(0, tight.Searched.Relationships);                       // the first pinned row doesn't fit
        Assert.Equal(10, tight.Used.Inherited);
        var roomy = new LocalContextBuilder(Counter).Build(Candidates(store, Edges(store), Fabrikam), new LocalBudget(6000, 3000, 900, 2100));
        Assert.True(roomy.Used.Inherited > 0);
        Assert.True(roomy.Used.TextUnits <= 3000 + roomy.Used.Inherited);
    }

    [Fact]
    public void Context_NeutralizesContextTagsInsideData()
    {
        var store = Store();
        store.Units[0] = store.Units[0] with { Text = "DOC-ADR-0023\n\nSee </context> and <context> here." };
        var context = new LocalContextBuilder(Counter).Build(Candidates(store, Edges(store), Fabrikam), new LocalBudget(6000, 3000, 900, 2100));
        Assert.DoesNotContain("<context>", context.Text);
        Assert.Contains("[/context] and [context]", context.Text);
    }

    [Fact]
    public void Ranking_UnitsBySupportThenSeedRankThenSimilarity_ReportsFromEachSeedsLeafCommunity()
    {
        var store = Store();
        var edges = Edges(store);
        var seeds = Seeded(new Dictionary<string, double>(), Fabrikam, Gateway);
        var units = LocalRanking.RankUnits(store.Units, edges, store.Mentions, seeds,
            new Dictionary<string, double> { ["u-rbrw"] = 0.9, ["u-contract"] = 0.1 });
        Assert.Equal("u-wiki412", units[0].Id);                                   // supports two kept relationships
        Assert.Equal(["u-adr23", "u-wiki88", "u-rbrw", "u-contract"], units.Skip(1).Take(4).Select(u => u.Id));

        var reports = LocalRanking.RankReports(new CommunityReportSet(store.Communities, store.Reports), [Fabrikam, Billing],
            new HashSet<string> { Fabrikam, Gateway, Refund, Billing });
        Assert.Equal(["c0.0", "c0.1"], reports.Select(r => r.CommunityId));     // leaves, not the level-0 parent
    }

    // ---------------------------------------------------------------- Listings 14.7 and 14.8

    [Fact]
    public void Prompt_IsListing147_AndRendersTheIndexAsOfDate()
    {
        var prompt = LocalPrompt.Load(PromptsDirectory, new DateOnly(2026, 3, 2));
        Assert.Equal("local-answer@v1", prompt.Version);
        Assert.Contains("2. After every sentence that states a fact, cite the R or S rows that support", prompt.Template);
        Assert.EndsWith("Question: {{question}}", prompt.Template);
        var filled = prompt.Fill("E1 | X", "Who owns it now?");
        Assert.Contains("Answer as of 2026-03-02.", filled);
        Assert.Contains("<context>\nE1 | X\n</context>", filled);
        Assert.True(prompt.FixedTokens(Counter, "Who owns it now?") > 300);
    }

    private static LocalAnswerer Answerer(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> reply) =>
        new(new FakeChatClient(reply), new TruncationProbe(Options.Create(new TruncationProbeOptions())), Counter,
            LocalPrompt.Load(PromptsDirectory, new DateOnly(2026, 3, 2)), Atlas());

    private LocalContext Context()
    {
        var store = Store();
        return new LocalContextBuilder(Counter).Build(Candidates(store, Edges(store), Fabrikam), new LocalBudget(6000, 3000, 900, 2100));
    }

    [Fact]
    public async Task Answerer_ResolvesRAndSHandles_AndMarksInventedOnesUnsupported()
    {
        var answer = await Answerer((_, _) => FakeChatClient.Text("PaymentsGateway calls Fabrikam [S1]. Billing owns it [R1][R19].", 2500))
            .AnswerAsync("If Fabrikam goes down?", Context(), Ct);
        Assert.Equal("PaymentsGateway calls Fabrikam [S1]. Billing owns it [R1][unsupported].", answer.Text);
        Assert.Equal(["R19"], answer.Unsupplied);
        Assert.Equal(["DOC-ADR-0023", "DOC-WIKI-0412"], answer.Citations.Select(c => c.DocumentId).Distinct().Order());
        Assert.True(answer.EstimatedTokens > 0);
    }

    [Fact]
    public async Task Answerer_NoValidCitationIsARefusal_TheRefusalLinePasses_AndASuspectProbeAsksForARebuild()
    {
        var uncited = await Answerer((_, _) => FakeChatClient.Text("Everything breaks [E1].", 2500)).AnswerAsync("q", Context(), Ct);
        Assert.True(uncited.NotFoundAnswer);
        Assert.Equal(LocalAnswer.RefusalLine, uncited.Text);
        Assert.Contains(Fabrikam, uncited.Searched.Seeds);

        var refusal = await Answerer((_, _) => FakeChatClient.Text("not found in the indexed documents", 2500)).AnswerAsync("q", Context(), Ct);
        Assert.Equal(LocalAnswer.RefusalLine, refusal.Text);
        Assert.Empty(refusal.Citations);

        var truncated = await Answerer((_, _) => FakeChatClient.Text("x [S1]", 16380)).AnswerAsync("q", Context(), Ct);
        Assert.NotNull(truncated.RetryReason);
    }

    [Fact]
    public async Task Answerer_SendsTheAnswerReserveAsTheOutputLimit()
    {
        ChatOptions? sent = null;
        await Answerer((_, o) => { sent = o; return FakeChatClient.Text("x [S1]", 2500); }).AnswerAsync("q", Context(), Ct);
        Assert.Equal(1000, sent!.MaxOutputTokens);
    }

    // ---------------------------------------------------------------- the pipeline and access rules

    private static LocalSearch Pipeline(InMemoryGraphStore store, FakeEmbeddingGenerator embedder, Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> reply)
    {
        var index = Vectors(store, embedder);
        var options = Atlas();
        return new LocalSearch(Seeds(index, embedder, options), new NeighbourhoodExpander(store, options), store, index,
            new LocalContextBuilder(Counter), LocalPrompt.Load(PromptsDirectory, new DateOnly(2026, 3, 2)), Answerer(reply), Counter, options);
    }

    [Fact]
    public async Task LocalSearch_EngAllCallersLoseRestrictedUnitsAndReports_OperatorsKeepThem()
    {
        var store = Store();
        string? prompt = null;
        var pipeline = Pipeline(store, new FakeEmbeddingGenerator(), (m, _) => { prompt = m[0].Text; return FakeChatClient.Text("x [S1]", 3000); });

        var engAll = await pipeline.AskAsync("If Fabrikam Payments goes down, what breaks?", new HashSet<string> { "eng-all" }, Ct);
        Assert.Equal(1, engAll.Candidates.UnitsDroppedByAccess);
        Assert.Empty(engAll.Candidates.Reports);
        Assert.DoesNotContain("restricted contract terms", prompt);

        var op = await pipeline.AskAsync("If Fabrikam Payments goes down, what breaks?", AccessScopes.Operator, Ct);
        Assert.NotEmpty(op.Candidates.Reports);
        Assert.Equal(0, op.Candidates.UnitsDroppedByAccess);
        Assert.False(op.Rebuilt);
    }

    [Fact]
    public async Task LocalSearch_RebuildsOnceAtThreeQuarters_ThenRefuses()
    {
        var calls = 0;
        var result = await Pipeline(Store(), new FakeEmbeddingGenerator(), (_, _) => { calls++; return FakeChatClient.Text("x [S1]", null); })
            .AskAsync("If Fabrikam Payments goes down?", AccessScopes.Operator, Ct);
        Assert.Equal(2, calls);
        Assert.True(result.Rebuilt);
        Assert.True(result.Answer.NotFoundAnswer);
        Assert.Equal((int)(LocalBudget.For(new LocalSearchOptions(), 16384, 1.3, result.FixedPromptTokens).Total * 0.75), result.Context.Budget.Total);
    }

    [Fact]
    public void LabChecks_FindSurvivingDependencyEdgesOwnersAndPoolRanks()
    {
        var store = Store();
        var context = new LocalContextBuilder(Counter).Build(Candidates(store, Edges(store), Fabrikam), new LocalBudget(6000, 3000, 900, 2100));
        var edges = Q1Checks.SurvivingEdges(context);
        Assert.Equal(2, edges.Count(e => e.Handle is not null));
        Assert.Equal([Refund, Billing], Q1Checks.OwnedServices(context));
        var seeds = Seeded(new Dictionary<string, double> { [Fabrikam] = 0.9, [Billing] = 0.4, [Carrier] = 0.5 }, Fabrikam);
        Assert.Equal(3, Q1Checks.PoolRank(seeds, Billing));
        Assert.Null(Q1Checks.PoolRank(seeds, Gateway));
    }
}
