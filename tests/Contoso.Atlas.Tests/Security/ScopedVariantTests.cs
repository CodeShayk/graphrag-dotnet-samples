using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Embeddings.Neo4j;
using Contoso.Atlas.Core.Embeddings.PostgreSql;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Security;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Tests.Fakes;
using Contoso.Atlas.Tests.Search;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using GraphEntity = Contoso.Atlas.Core.Storage.GraphEntity;
using GraphRelationship = Contoso.Atlas.Core.Storage.GraphRelationship;

namespace Contoso.Atlas.Tests.Security;

// Chapter 20, completed: scoped report variants, the scoped embedding index, the scoped weight and the erasure log.
public sealed class ScopedVariantTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));
    private static readonly string PromptsDirectory = Path.Combine(AppContext.BaseDirectory, "prompts");
    private static readonly IReadOnlySet<string> EngAll = new HashSet<string> { "eng-all" };

    private static string TempFolder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "atlas-var-" + Guid.NewGuid().ToString("N"))).FullName;

    // ---------------------------------------------------------------- the scoped weight

    [Fact]
    public void ScopedWeight_TravelsToStorage_AndRanksTheScopedRowForEngAll()
    {
        var resolved = new Core.Resolution.GraphRelationship("a", "b", "", "full", 12, ["u1", "u2"], ["eng-all", "fin-eng-restricted"], false)
            { ScopedDescription = "eng-all only", ScopedWeight = 3 };
        var stored = ResolvedGraphMapping.ToStorage(resolved);
        Assert.Equal(3, stored.ScopedWeight);
        var forSamir = DerivedVisibility.ForCaller(stored, EngAll)!;
        Assert.Equal(("eng-all only", 3.0), (forSamir.Description, forSamir.Weight));
        Assert.Equal(("full", 12.0), (DerivedVisibility.ForCaller(stored, AccessScopes.Operator)!.Description, DerivedVisibility.ForCaller(stored, AccessScopes.Operator)!.Weight));
        Assert.Contains("r.scopedWeight = row.scopedWeight", Neo4jGraphStore.UpsertRelationshipsCypher);
        Assert.Contains("scoped_weight = EXCLUDED.scoped_weight", PostgresGraphStore.UpsertRelationshipsSql);
        Assert.Contains("ADD COLUMN IF NOT EXISTS scoped_weight double precision", PostgresGraphStore.SchemaSql);
    }

    // ---------------------------------------------------------------- scoped report variants

    private static InMemoryGraphStore MixedWorld()
    {
        var store = SearchWorld.Store();
        int i = store.Entities.FindIndex(e => e.Id == SearchWorld.Fabrikam);
        store.Entities[i] = store.Entities[i] with
        {
            AclGroups = ["eng-all", "fin-eng-restricted"],
            Description = "Card processor. Fabrikam guarantees 99.95% monthly availability.",
            ScopedDescription = "Card and payout processor that PaymentsGateway calls.",
        };
        for (int r = 0; r < store.Relationships.Count; r++)
            store.Relationships[r] = store.Relationships[r] with
            {
                AclGroups = store.Relationships[r].TextUnitIds.Contains("u-contract") ? ["fin-eng-restricted"] : ["eng-all"],
            };
        return store;
    }

    private static ReportGenerator Generator(IChatClient chat, InMemoryGraphStore store, ReportRunLog log, bool variants) =>
        new(chat, new ReportContextBuilder(Counter), ReportPrompt.Load(PromptsDirectory), Counter,
            new TruncationProbe(Options.Create(new TruncationProbeOptions())),
            new CitationResolver(store, ReportPrompt.Load(PromptsDirectory), log, NullLogger<CitationResolver>.Instance), store,
            new LoggedReportQuarantine(log), log, NullLogger<ReportGenerator>.Instance, variants ? new ScopedReportVariants(store) : null);

    private static string Draft() => JsonSerializer.Serialize(new ReportDraft("Fabrikam dependency", "Payments call Fabrikam.", 7, "Payments stop.",
        [new FindingDraft("PaymentsGateway calls Fabrikam.", "It is the integration point.", ["R1"])]), AIJsonUtilities.DefaultOptions);

    [Fact]
    public async Task Variants_AMixedCommunityGetsASecondReportBuiltFromWhatEngAllMaySee()
    {
        var store = MixedWorld();
        var prompts = new List<string>();
        var chat = new FakeChatClient((m, _) => { lock (prompts) prompts.Add(string.Concat(m.Select(x => x.Text))); return FakeChatClient.Text(Draft(), 900, 200); });
        var community = new GraphCommunity("c0.0", 1, "c0", [SearchWorld.Fabrikam, SearchWorld.Gateway, SearchWorld.Refund]);
        var reports = await Generator(chat, store, new ReportRunLog(), variants: true)
            .GenerateAsync([community], new HashSet<string> { "c0.0" }, new Dictionary<string, CommunityReport>(), 4000, null, Ct);

        var report = Assert.Single(reports);
        Assert.Equal(["eng-all", "fin-eng-restricted"], report.AclGroups);               // mixed: the contract is in its provenance
        var variant = Assert.IsType<CommunityReport>(report.ScopedVariant);
        Assert.Equal(["eng-all"], variant.AclGroups);
        Assert.Equal(["DOC-ADR-0023"], variant.SourceDocumentIds);
        Assert.All(variant.Findings.SelectMany(f => f.TextUnitIds), u => Assert.NotEqual("u-contract", u));
        Assert.Equal(2, prompts.Count);
        Assert.Contains("99.95%", prompts[0]);                                             // the full report saw the full description
        Assert.DoesNotContain("99.95%", prompts[1]);                                       // the variant saw the scoped one
        Assert.Contains("Card and payout processor that PaymentsGateway calls.", prompts[1]);
        Assert.DoesNotContain("Contract terms for refunds.", prompts[1]);                  // a restricted relationship stays out
        Assert.Same(report.ScopedVariant, store.Reports[^1].ScopedVariant);               // stored with its variant
    }

    [Fact]
    public async Task Variants_OnlyMixedCommunities_AndOnlyWhenRegistered()
    {
        var store = MixedWorld();
        var shared = new GraphCommunity("c0.1", 1, "c0", [SearchWorld.Billing, SearchWorld.Carrier]);
        var chat = new FakeChatClient((_, _) => FakeChatClient.Text(Draft(), 900, 200));
        var mixed = new GraphCommunity("c0.0", 1, "c0", [SearchWorld.Fabrikam, SearchWorld.Gateway, SearchWorld.Refund]);
        var off = await Generator(chat, store, new ReportRunLog(), variants: false)
            .GenerateAsync([mixed], new HashSet<string> { "c0.0" }, new Dictionary<string, CommunityReport>(), 4000, null, Ct);
        Assert.Null(Assert.Single(off).ScopedVariant);                                    // Chapter 12's generator, unchanged
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(Exposure.Shared, DerivedVisibility.Classify(SearchWorld.Report("x", 1, "t", "s").AclGroups));
        Assert.Equal(2, shared.EntityIds.Count);
    }

    [Fact]
    public void Variants_ReplaceAMixedReportForEngAll_StayHiddenWithoutOne_AndRoundTripAsJson()
    {
        var variant = SearchWorld.Report("c0.0", 1, "Fabrikam (eng-all)", "Payments call Fabrikam.", "u-adr23") with { AclGroups = ["eng-all"] };
        var mixed = SearchWorld.Report("c0.0", 1, "Fabrikam", "With the contract terms.", "u-adr23", "u-contract")
            with { AclGroups = ["eng-all", "fin-eng-restricted"], ScopedVariant = variant };
        Assert.Same(variant, DerivedVisibility.ForCaller(mixed, EngAll));
        Assert.Same(mixed, DerivedVisibility.ForCaller(mixed, AccessScopes.Operator));
        Assert.Null(DerivedVisibility.ForCaller(mixed with { ScopedVariant = null }, EngAll));
        var set = new DerivedVisibilityFilter().Apply(new CommunityReportSet([], [mixed]), EngAll);
        Assert.Equal("Fabrikam (eng-all)", Assert.Single(set.Reports).Title);
        Assert.Equal(variant, ScopedReportVariants.ForEngAll(mixed));

        var json = FindingsJson.SerializeVariant(variant);
        Assert.Equal(variant.Findings[0].TextUnitIds, FindingsJson.DeserializeVariant(json)!.Findings[0].TextUnitIds);
        Assert.Null(FindingsJson.DeserializeVariant(null));
        Assert.Contains("r.scopedVariant = row.scopedVariantJson", Neo4jGraphStore.UpsertCommunityReportsCypher);
        Assert.Contains("scoped_variant = EXCLUDED.scoped_variant", PostgresGraphStore.UpsertCommunityReportsSql);
        var findings = ReviewGate.Artifacts([], [], [mixed with { ScopedVariant = variant with { Summary = "Fabrikam guarantees 99.95% availability." } }], true);
        Assert.Contains(CanaryScan.Scan(findings), f => f.Kind.Contains("scoped variant", StringComparison.Ordinal));
    }

    [Fact]
    public void ScopedReportVariants_VisibleGraphDropsRestrictedRowsAndUsesScopedText()
    {
        var store = MixedWorld();
        var graph = new MemberGraph([.. store.Entities.Where(e => e.Id is SearchWorld.Fabrikam or SearchWorld.Refund)],
            [.. store.Relationships.Where(r => r.SourceId == SearchWorld.Fabrikam || r.TargetId == SearchWorld.Fabrikam)]);
        var visible = ScopedReportVariants.Visible(graph);
        Assert.Equal("Card and payout processor that PaymentsGateway calls.", visible.Entities.Single(e => e.Id == SearchWorld.Fabrikam).Description);
        Assert.DoesNotContain(visible.Relationships, r => r.TextUnitIds.Contains("u-contract"));
    }

    // ---------------------------------------------------------------- the scoped embedding index

    [Fact]
    public void ScopedIndex_IsItsOwnIndexOnScopedProperties_InBothStores()
    {
        Assert.Equal("entity_scoped_embedding", VectorTargets.Neo4jIndex(VectorTarget.ScopedEntities));
        Assert.Equal("Entity", VectorTargets.Neo4jLabel(VectorTarget.ScopedEntities));
        Assert.Contains(Neo4jVectorIndex.IndexStatements, s => s.Contains("ON e.scopedEmbedding", StringComparison.Ordinal));
        var search = Neo4jVectorIndex.SearchCypher(VectorTarget.ScopedEntities, searchClause: false);
        Assert.Contains("'entity_scoped_embedding'", search);
        Assert.Contains("e.scopedEmbeddingSpace = $space", search);
        Assert.Contains("VECTOR INDEX entity_scoped_embedding FOR", Neo4jVectorIndex.SearchCypher(VectorTarget.ScopedEntities, searchClause: true));
        Assert.Contains("SET e.scopedEmbedding = row.vector", Neo4jVectorIndex.VectorWriteCypher(VectorTarget.ScopedEntities));
        Assert.Contains("e.scopedEmbeddingInputHash = row.inputHash", Neo4jVectorIndex.VectorWriteCypher(VectorTarget.ScopedEntities));
        Assert.Contains("ORDER BY scoped_embedding <=> @query", PostgresVectorIndex.SearchSql(VectorTarget.ScopedEntities));
        Assert.Contains("WHERE scoped_embedding_space = @space", PostgresVectorIndex.SearchSql(VectorTarget.ScopedEntities));
        Assert.Contains("ADD COLUMN IF NOT EXISTS scoped_embedding vector(768)", PostgresVectorIndex.VectorsSql);
        Assert.Equal("scoped_embedding_space", VectorTargets.Column(VectorTarget.ScopedEntities, "embedding_space"));
        Assert.Equal("embedding_space", VectorTargets.Column(VectorTarget.Entities, "embedding_space"));
    }

    [Fact]
    public async Task ScopedIndex_EngAllCallersSeedThroughTheScopedVector()
    {
        var store = SearchWorld.Store();
        var embedder = new FakeEmbeddingGenerator();
        var index = SearchWorld.Vectors(store, embedder);
        const string question = "zebra quantum lattice";
        index.Vectors[VectorTarget.Entities][SearchWorld.Fabrikam] = embedder.Vector("completely unrelated payments words");
        index.Vectors[VectorTarget.ScopedEntities][SearchWorld.Fabrikam] = embedder.Vector(question);   // the scoped text matches
        var seeds = new SeedFinder(embedder, new EmbeddingInputs(Counter, Options.Create(new EmbeddingOptions())), index,
            AliasTable.Load(Path.Combine(TestCorpus.Root, "aliases.json")), new EmbeddingOptions().Space, Options.Create(new AtlasOptions()),
            NullLogger<SeedFinder>.Instance);
        var vector = (await embedder.GenerateAsync([question], cancellationToken: Ct))[0].Vector;
        var full = await seeds.FindAsync(question, vector, Ct);
        var scoped = await seeds.FindAsync(question, vector, Ct, scoped: true);
        Assert.True(scoped.Similarity[SearchWorld.Fabrikam] > full.Similarity.GetValueOrDefault(SearchWorld.Fabrikam));
        Assert.Equal(SearchWorld.Fabrikam, scoped.Seeds.First(s => s.Via == "vector").EntityId);
    }

    // ---------------------------------------------------------------- the erasure log

    [Fact]
    public async Task ErasureLog_TheCascadeWritesIdsNeverText_TheRecordCountsResidue_AndAReplayDeletesARestoredDocument()
    {
        var root = TempFolder();
        var indexing = Options.Create(new IndexingOptions { RunsPath = Path.Combine(root, "index", "runs") });
        var outputs = new FileStageOutputStore(Path.Combine(root, "outputs"));
        var cache = new FileDistributedCache(Path.Combine(root, "cache"));
        var log = new ErasureLog(indexing, TimeProvider.System);
        Assert.Equal(Path.Combine(root, "index", "erasure-log.jsonl"), log.Path);
        var unit = SearchWorld.U("u-wiki311", "DOC-WIKI-0311", "Shipment tracking FAQ text.");
        await outputs.PutAsync("chunk", "DOC-WIKI-0311-abc", new List<TextUnit> { unit }, Ct);
        using (CacheScope.Begin("u-wiki311"))
            await cache.SetAsync("k", [1], new Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions(), Ct);
        var accessor = new IndexRunContextAccessor();
        await new ErasureCascade(outputs, cache, accessor, log).EvictAsync(["DOC-WIKI-0311"], Ct);

        var entry = Assert.Single(await log.ReadAsync(Ct));
        Assert.Equal(("DOC-WIKI-0311", "u-wiki311"), (entry.DocumentId, Assert.Single(entry.TextUnitIds)));
        Assert.DoesNotContain("Shipment", await File.ReadAllTextAsync(log.Path, Ct));
        var record = await outputs.GetAsync<ErasureRecord>("erasure", "DOC-WIKI-0311", Ct);
        Assert.Equal((1, 0), (record!.CacheEntries, record.ResidualCacheEntries));

        var restored = SearchWorld.Store();                                                // a backup brings the page back
        restored.Units.Add(unit);
        Assert.Equal(["DOC-WIKI-0311"], await log.ReplayAsync(restored, Ct));
        Assert.DoesNotContain(restored.Units, u => u.DocumentId == "DOC-WIKI-0311");
        Assert.Empty(await log.ReplayAsync(restored, Ct));                                 // nothing left to delete

        Assert.False(ReviewGate.RunRecord(new GateRunFacts(new Dictionary<string, string>(), new Dictionary<string, string>(), "a", "e", "a", "e",
            0, true, false, ResidualCacheEntries: 2)).Passed);
        Assert.False(ReviewGate.RunRecord(new GateRunFacts(new Dictionary<string, string>(), new Dictionary<string, string>(), "a", "e", "a", "e",
            0, true, false, ResidualStoreCopies: ["DOC-WIKI-0311: text unit 1"])).Passed);
    }
}
