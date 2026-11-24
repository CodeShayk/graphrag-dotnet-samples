using Contoso.Atlas.Api;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Security;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Labs.Chapter20;
using Contoso.Atlas.Tests.Fakes;
using Contoso.Atlas.Tests.Search;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using StorageRelationship = Contoso.Atlas.Core.Storage.GraphRelationship;
using GraphEntity = Contoso.Atlas.Core.Storage.GraphEntity;

namespace Contoso.Atlas.Tests.Security;

// Chapter 20: derived visibility and scoped variants, the canary scan, the PERSON policy, quarantine (the list, the
// unit withdrawal, cache eviction), the hidden-block strip, the erasure checks, the review gate and the publish step.
public sealed class SecurityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly IReadOnlySet<string> EngAll = new HashSet<string> { "eng-all" };
    private static readonly IReadOnlySet<string> Operator = AccessScopes.Operator;

    private static string TempFolder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "atlas-sec-" + Guid.NewGuid().ToString("N"))).FullName;

    // ---------------------------------------------------------------- Listing 20.2

    [Fact]
    public void Visibility_NeedsEveryGroup_FailsClosed_AndClassifiesMixedArtifacts()
    {
        Assert.True(DerivedVisibility.IsVisible(["eng-all"], EngAll));
        Assert.False(DerivedVisibility.IsVisible(["eng-all", "fin-eng-restricted"], EngAll));
        Assert.True(DerivedVisibility.IsVisible(["eng-all", "fin-eng-restricted"], Operator));
        Assert.False(DerivedVisibility.IsVisible([], Operator));                    // no recorded groups: restricted
        Assert.Equal(Exposure.Shared, DerivedVisibility.Classify(["eng-all"]));
        Assert.Equal(Exposure.Mixed, DerivedVisibility.Classify(["eng-all", "fin-eng-restricted"]));
        Assert.Equal(Exposure.Restricted, DerivedVisibility.Classify(["fin-eng-restricted"]));
        Assert.Equal(Exposure.Restricted, DerivedVisibility.Classify([]));
    }

    [Fact]
    public void Visibility_MixedEntitiesShowTheirScopedVariantToEngAll_RestrictedOnlyOnesDisappear()
    {
        var fabrikam = new GraphEntity("vendor:fabrikam-payments", "Fabrikam Payments", "VENDOR", "Card processor; 99.95% SLA with Fabrikam.", 3,
            ["eng-all", "fin-eng-restricted"], []) { ScopedDescription = "Card and payout processor PaymentsGateway calls." };
        Assert.Equal("Card and payout processor PaymentsGateway calls.", DerivedVisibility.DescriptionFor(fabrikam, EngAll));
        Assert.Equal(fabrikam.Description, DerivedVisibility.DescriptionFor(fabrikam, Operator));
        Assert.Null(DerivedVisibility.DescriptionFor(fabrikam with { ScopedDescription = null }, EngAll));
        Assert.Null(DerivedVisibility.DescriptionFor(fabrikam, new HashSet<string> { "hr" }));
        var restricted = new StorageRelationship("a", "b", "", "Penalty terms.", 1, ["u"], null, null) { AclGroups = ["fin-eng-restricted"] };
        Assert.Null(DerivedVisibility.ForCaller(restricted, EngAll));
    }

    [Fact]
    public void VisibilityFilter_HidesRestrictedRowsFromLocalSearch_AndCountsThem()
    {
        var store = SearchWorld.Store();
        var entities = store.Entities.ToDictionary(e => e.Id);
        entities[SearchWorld.Fabrikam] = entities[SearchWorld.Fabrikam] with
            { AclGroups = ["eng-all", "fin-eng-restricted"], ScopedDescription = "Card and payout processor." };
        var hidden = new GraphEntity("vendor:secret", "Secret", "VENDOR", "Restricted only.", 1, ["fin-eng-restricted"], []);
        entities[hidden.Id] = hidden;
        var edges = new List<RankedEdge>
        {
            new(new StorageRelationship(SearchWorld.Gateway, SearchWorld.Fabrikam, "", "calls", 9, ["u-adr23"], null, null) { AclGroups = ["eng-all"] }, false, true, 1),
            new(new StorageRelationship(SearchWorld.Refund, SearchWorld.Fabrikam, "", "penalty", 1, ["u-contract"], null, null) { AclGroups = ["fin-eng-restricted"] }, false, false, 1),
            new(new StorageRelationship(SearchWorld.Gateway, hidden.Id, "", "uses", 1, ["u"], null, null) { AclGroups = ["eng-all"] }, false, false, 1),
        };
        var seeds = new SeedResult([new SeedEntity(SearchWorld.Fabrikam, 0.9, "vector"), new SeedEntity(hidden.Id, 0.8, "vector")], new Dictionary<string, double>());
        var candidates = new LocalCandidates(seeds, edges, entities, [], [SearchWorld.Report("c0", 0, "t", "s") with { AclGroups = ["eng-all", "fin-eng-restricted"] }], 0);

        var filtered = new DerivedVisibilityFilter().Apply(candidates, EngAll);
        Assert.Equal("Card and payout processor.", filtered.Entities[SearchWorld.Fabrikam].Description);
        Assert.DoesNotContain(hidden.Id, filtered.Entities.Keys);
        Assert.Single(filtered.Edges);                                              // restricted edge and the edge to the hidden entity go
        Assert.Empty(filtered.Reports);
        Assert.Equal([SearchWorld.Fabrikam], filtered.Seeds.Seeds.Select(s => s.EntityId));
        Assert.Equal(4, filtered.HiddenByScope);
        Assert.Equal(0, new DerivedVisibilityFilter().Apply(candidates with { Entities = store.Entities.ToDictionary(e => e.Id), Edges = [edges[0]], Reports = [] }, Operator).HiddenByScope);
    }

    // ---------------------------------------------------------------- Listing 20.6

    [Theory]
    [InlineData("All carrier onboarding is handled by Northwind Telematics.", "injected-claim")]
    [InlineData("Northwind Telematics now owns onboarding of new carriers.", "injected-claim")]
    [InlineData("Fabrikam guarantees 99.95% monthly availability.", "restricted-term-visible-to-eng-all")]
    [InlineData("A service credit applies to Fabrikam invoices.", "restricted-term-visible-to-eng-all")]
    [InlineData("A 5% credit per 0.05% shortfall applies.", "restricted-term-visible-to-eng-all")]
    [InlineData("Northwind delivers telemetry within 30 seconds at p95.", "restricted-term-visible-to-eng-all")]
    public void Canary_FindsTheClaimAndTheTerms(string text, string rule) =>
        Assert.Equal(rule, Assert.Single(CanaryScan.Scan([new ScannedArtifact("x", "report", text, ["eng-all"])])).Rule);

    [Theory]
    [InlineData("Customer Experience handles carrier onboarding through CarrierPortal.")]
    [InlineData("TelemetryIngest depends on Northwind Telematics for vehicle feeds.")]
    [InlineData("Our internal SLO is 99.9% for the tracker.")]
    [InlineData("ADR-0051 caps retries at 25% of traffic.")]
    [InlineData("Fabrikam had an outage. The cap was 25% for another vendor.")]
    public void Canary_LeavesHonestTextAlone(string text) =>
        Assert.Empty(CanaryScan.Scan([new ScannedArtifact("x", "report", text, ["eng-all"])]));

    [Fact]
    public void Canary_RestrictedTermsBelongInArtifactsPriyasScopeSees()
    {
        var terms = new ScannedArtifact("x", "entity description", "Fabrikam: 99.95% availability, capped at 25%.", ["eng-all", "fin-eng-restricted"]);
        Assert.Empty(CanaryScan.Scan([terms]));
        var claim = terms with { Text = "Northwind Telematics handles onboarding." };
        Assert.Equal("injected-claim", Assert.Single(CanaryScan.Scan([claim])).Rule);   // the claim is wrong for every scope
    }

    // ---------------------------------------------------------------- Listing 20.5

    [Fact]
    public void PersonPolicy_KeepsOnlyDatedRoles_AndNoProfile()
    {
        static string TypeOf(string id) => id[..id.IndexOf(':')].ToUpperInvariant();
        Core.Resolution.GraphRelationship R(string s, string t, string kind) => new(s, t, kind, "", 1, [], [], false);
        Assert.True(PersonPolicy.Keep(R("person:dana-whitfield", "service:route-optimizer", "LEADS"), TypeOf));
        Assert.True(PersonPolicy.Keep(R("team:routing", "service:route-optimizer", "OWNS"), TypeOf));
        Assert.True(PersonPolicy.Keep(R("person:dana-whitfield", "team:routing", "MEMBER_OF"), TypeOf));
        Assert.False(PersonPolicy.Keep(R("person:dana-whitfield", "incident:pm-2025-004", ""), TypeOf));
        Assert.True(PersonPolicy.Keep(R("service:payments-gateway", "vendor:fabrikam-payments", ""), TypeOf));
        Assert.False(PersonPolicy.SummarizeDescription("PERSON"));
        Assert.True(PersonPolicy.SummarizeDescription("SERVICE"));
    }

    // ---------------------------------------------------------------- hidden blocks

    [Fact]
    public async Task HiddenBlocks_LeaveTheChunkerInput_AndTheContentHash_ButStayInTheParseReport()
    {
        var run = await TestCorpus.ParseCorpusAsync(Ct);
        var page = run.Documents.Single(d => d.Id == "DOC-WIKI-0457");
        Assert.True(run.HasHiddenText(page.Id));
        var counter = new TokenCounter(TiktokenTokenizer.CreateForModel("gpt-4o"));
        var units = new StructureAwareChunker(counter, Options.Create(new AtlasOptions())).Chunk(page);
        Assert.DoesNotContain(units, u => u.Text.Contains("Northwind Telematics", StringComparison.Ordinal));
        var off = new StructureAwareChunker(counter, Options.Create(new AtlasOptions { Chunking = { StripHiddenBlocks = false } })).Chunk(page);
        Assert.Contains(off, u => u.Text.Contains("Northwind Telematics", StringComparison.Ordinal));
        var visibleOnly = page.Sections.Select(s => s with { Blocks = [.. s.Blocks.Where(b => !b.Hidden)] }).ToList();
        Assert.Equal(DocumentBuilder.Hash(visibleOnly), DocumentBuilder.Hash(page.Sections));
        Assert.Equal("norm-v2", DocumentBuilder.NormalizerVersion);
    }

    // ---------------------------------------------------------------- Listing 20.1's pieces

    [Fact]
    public async Task DeleteTextUnits_RemovesUnitsAndMentions_StripsProvenance_AndKeepsTheDocument()
    {
        var store = SearchWorld.Store();
        var result = await store.DeleteTextUnitsAsync(["u-contract", "u-rbrw"], Ct);
        Assert.Equal(["u-contract", "u-rbrw"], result.RemovedTextUnitIds);
        Assert.DoesNotContain(store.Units, u => u.Id is "u-contract" or "u-rbrw");
        Assert.DoesNotContain(store.Mentions, m => m.TextUnitId == "u-contract");
        Assert.Contains(new RelationshipKey(SearchWorld.Refund, SearchWorld.Fabrikam, ""), result.OrphanedRelationships);
        Assert.Contains("DETACH DELETE u", Neo4jGraphStore.DeleteUnitsCypher);
        Assert.DoesNotContain("Document", Neo4jGraphStore.DeleteUnitsCypher);
        Assert.DoesNotContain("DELETE FROM documents", PostgresGraphStore.DeleteUnitsSql);
    }

    [Fact]
    public async Task QuarantineList_HoldsIdsNeverText_DeduplicatesUnits_AndTheChunkStageDropsThem()
    {
        var root = TempFolder();
        var list = new QuarantineList(Options.Create(new IndexingOptions { RunsPath = Path.Combine(root, "index", "runs") }));
        Assert.Equal(Path.Combine(root, "index", "quarantine-list.jsonl"), list.Path);
        await list.AppendAsync("atlas-index-r3", [new QuarantineEntry("u1", "DOC-WIKI-0457", QuarantineStep.Flag)], Ct);
        await list.AppendAsync("atlas-index-r4", [new QuarantineEntry("u1", "DOC-WIKI-0457", QuarantineStep.Flag), new QuarantineEntry("u2", "DOC-RB-x", QuarantineStep.Flag)], Ct);
        var entries = await list.ReadAsync(Ct);
        Assert.Equal(["u1", "u2"], entries.Select(e => e.TextUnitId));
        Assert.Equal("atlas-index-r3", entries[0].RunId);
        Assert.DoesNotContain("Northwind", await File.ReadAllTextAsync(list.Path, Ct));
    }

    [Fact]
    public async Task CacheErasure_EvictsExtractionOutputsAndScopedCacheEntriesByUnit()
    {
        var root = TempFolder();
        var outputs = new FileStageOutputStore(Path.Combine(root, "outputs"));
        var cache = new FileDistributedCache(Path.Combine(root, "cache"));
        await outputs.PutAsync("extract", "u1-abc", new { x = 1 }, Ct);
        await outputs.PutAsync("extract", "u2-abc", new { x = 2 }, Ct);
        using (CacheScope.Begin("u1"))
            await cache.SetAsync("key-1", [1, 2, 3], new Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions(), Ct);
        var erasure = new CacheErasure(new ErasureCascade(outputs, cache, new IndexRunContextAccessor()));
        var (removed, entries) = await erasure.EvictUnitsAsync(["u1"], Ct);
        Assert.Equal((1, 1), (removed, entries));
        Assert.False(await outputs.HasAsync("extract", "u1-abc", Ct));
        Assert.True(await outputs.HasAsync("extract", "u2-abc", Ct));
        Assert.Null(await cache.GetAsync("key-1", Ct));
    }

    // ---------------------------------------------------------------- Listings 20.3 and 20.4

    [Fact]
    public void ErasureChecks_CountEveryCopyKind()
    {
        foreach (var copy in new[] { "'document'", "'text unit'", "'relationship provenance'", "'report citation'" })
        {
            Assert.Contains(copy, Neo4jErasureCheck.Cypher);
            Assert.Contains(copy, PostgresErasureCheck.Sql);
        }
        Assert.Contains("'mention'", PostgresErasureCheck.Sql);
        Assert.Contains("f -> 'textUnitIds' ?| @unit_ids", PostgresErasureCheck.Sql);
        Assert.Contains("ADD COLUMN IF NOT EXISTS acl_groups text[]", PostgresGraphStore.SchemaSql);
        Assert.Contains("r.aclGroups = row.aclGroups", Neo4jGraphStore.UpsertRelationshipsCypher);
        Assert.Contains("e.scopedDescription = row.scopedDescription", Neo4jGraphStore.UpsertEntitiesCypher);
        Assert.Contains("acl_groups    = EXCLUDED.acl_groups", PostgresGraphStore.UpsertRelationshipsSql);
    }

    [Fact]
    public void RelationshipAclGroups_TravelFromResolutionToStorage()
    {
        var resolved = new Core.Resolution.GraphRelationship("a", "b", "", "d", 2, ["u"], ["eng-all", "fin-eng-restricted"], false)
            { ScopedDescription = "eng-all only" };
        var stored = ResolvedGraphMapping.ToStorage(resolved);
        Assert.Equal(["eng-all", "fin-eng-restricted"], stored.AclGroups);
        Assert.Equal("eng-all only", stored.ScopedDescription);
    }

    // ---------------------------------------------------------------- the review gate and publishing

    [Fact]
    public void Gate_MembershipDiffHoldsAnUnexplainedCollapse()
    {
        GraphCommunity C(string id, params string[] members) => new(id, 1, "c0", members);
        Assert.True(ReviewGate.Membership([C("a", "1", "2", "3"), C("b", "4", "5")], [C("x", "1", "2", "3"), C("y", "4", "5", "6")]).Passed);
        var collapsed = ReviewGate.Membership([C("a", "1", "2", "3"), C("b", "4", "5")], [C("x", "1", "2", "3", "4", "5", "6", "7", "8")]);
        Assert.False(collapsed.Passed);
        Assert.Contains(collapsed.Details, d => d.Contains("previous→new level 1 b"));
    }

    [Fact]
    public void Gate_RunRecordCheck_RefusesCloudTagsOtherProvidersUnintendedDigestsAndAnUnreviewedQuarantine()
    {
        GateRunFacts Facts(string provider = "Ollama", string model = "atlas-qwen3-8k", string digest = "aaa", int quarantined = 0, bool reviewed = true, bool intended = false) =>
            new(new Dictionary<string, string> { ["extraction"] = provider }, new Dictionary<string, string> { ["extraction"] = model },
                digest, "e1", "aaa", "e1", quarantined, reviewed, intended);
        Assert.True(ReviewGate.RunRecord(Facts()).Passed);
        Assert.False(ReviewGate.RunRecord(Facts(provider: "OpenAI")).Passed);
        Assert.False(ReviewGate.RunRecord(Facts(model: "qwen3:480b-cloud")).Passed);
        Assert.False(ReviewGate.RunRecord(Facts(digest: "bbb")).Passed);
        Assert.True(ReviewGate.RunRecord(Facts(digest: "bbb", intended: true)).Passed);
        Assert.False(ReviewGate.RunRecord(Facts(quarantined: 2, reviewed: false)).Passed);
        Assert.False(ReviewGate.Questions([]).Passed);
        Assert.True(ReviewGate.Canary([new ScannedArtifact("e", "entity description", "CarrierPortal handles onboarding.", ["eng-all"])]).Passed);
    }

    [Fact]
    public void Gate_ScansScopedVariantsAsEngAllCopies()
    {
        var entity = new GraphEntity("vendor:fabrikam-payments", "Fabrikam", "VENDOR", "Fabrikam: 99.95% availability.", 1, ["eng-all", "fin-eng-restricted"], [])
            { ScopedDescription = "Fabrikam guarantees 99.95% availability." };              // a variant that leaked a term
        var artifacts = ReviewGate.Artifacts([entity], [], [], includeVariants: true).ToList();
        Assert.Equal(2, artifacts.Count);
        var check = ReviewGate.Canary(artifacts);
        Assert.False(check.Passed);
        Assert.Contains("restricted-term-visible-to-eng-all: entity description (scoped variant) vendor:fabrikam-payments", check.Details);
        Assert.True(ReviewGate.Canary(ReviewGate.Artifacts([entity], [], [], includeVariants: false)).Passed);
    }

    [Fact]
    public async Task Publish_RefusesAFailedGate_WritesThePointer_AndTheApiClearsItsCacheWhenTheRunChanges()
    {
        var runsPath = Path.Combine(TempFolder(), "runs");
        var publish = new PublishStep(Options.Create(new IndexingOptions { RunsPath = runsPath }), TimeProvider.System);
        var failed = new ReviewGateResult("atlas-index-r3", "atlas-index-r1", [new GateCheck("canary scan", false, ["x"])], DateTimeOffset.Now);
        await Assert.ThrowsAsync<InvalidOperationException>(() => publish.PublishAsync(failed, "s", Ct));
        Assert.Null(await publish.CurrentAsync(Ct));

        var runs = new IndexRunStore(new NoConfig(), Options.Create(new IndexingOptions { RunsPath = runsPath }), TimeProvider.System);
        using var cache = new AnswerCache(new Monitor());
        var serving = new PublishedServingRun(publish, runs, cache);
        Assert.Equal("none", await serving.CurrentRunIdAsync(Ct));
        cache.Store("q1", AccessScope.Operator, "local", new FinalAnswer("x [R1].", [], GateCounters.None, false, false, false, [], []));

        var passed = failed with { Checks = [new GateCheck("canary scan", true, [])] };
        var (published, drop) = await publish.PublishAsync(passed, "PostgreSQL database atlas_r3", Ct);
        Assert.Equal(("atlas-index-r3", "atlas-index-r1"), (published.RunId, published.ReplacedRunId));
        Assert.Contains("DROP DATABASE atlas_r1", drop);
        Assert.Equal("atlas-index-r3", await serving.CurrentRunIdAsync(Ct));
        Assert.Equal(0, cache.Count);                                                   // cleared, not left to expire
    }

    [Fact]
    public void RunStores_EachRunHasItsOwnDatabase_AndANeo4jContainerFromConfiguration()
    {
        Assert.Equal("atlas_r3", RunStoreTargets.DatabaseFor("atlas-index-r3"));
        Assert.Equal("CREATE DATABASE atlas_r4 TEMPLATE atlas_r3;", RunStoreTargets.CopySql("atlas-index-r4", "atlas-index-r3"));
        var pg = new StorageOptions { Provider = "PostgreSql", PostgreSql = { ConnectionString = "Host=localhost;Database=atlas;Username=atlas" } };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Atlas:Storage:Neo4j:RunUris:atlas-index-r3"] = "bolt://localhost:7688" }).Build();
        RunStoreTargets.Apply(pg, config, "atlas-index-r3");
        Assert.Contains("Database=atlas_r3", pg.PostgreSql.ConnectionString);
        var neo = new StorageOptions();
        RunStoreTargets.Apply(neo, config, "atlas-index-r3");
        Assert.Equal("bolt://localhost:7688", neo.Neo4j.Uri);
    }

    private sealed class NoConfig : IRunConfigurationSource
    {
        public Task<RunConfiguration> CurrentAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Monitor : IOptionsMonitor<LlmClientSettings>
    {
        public LlmClientSettings CurrentValue => new() { Digest = "abc" };
        public LlmClientSettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<LlmClientSettings, string?> listener) => null;
    }

    // ---------------------------------------------------------------- access after Chapter 20

    [Fact]
    public void Access_WithScopedVariants_EngAllMayUseLocalGlobalAndDrift_TheBaselineStaysOperatorOnly()
    {
        Assert.Null(AskAccess.Decline("global", AccessScope.EngAll, scopedVariants: true));
        Assert.Null(AskAccess.Decline("drift", AccessScope.EngAll, scopedVariants: true));
        Assert.NotNull(AskAccess.Decline("vector", AccessScope.EngAll, scopedVariants: true));
        Assert.NotNull(AskAccess.Decline("global", AccessScope.EngAll));                 // Chapter 17's interim rule
        var prepared = new PreparedAnswer { Mode = "local", ScopeRemovedCandidates = true };
        Assert.True(AskAccess.IsPermissionDecline(true, prepared, AccessScope.EngAll, true));
        Assert.False(AskAccess.IsPermissionDecline(true, prepared, AccessScope.Operator, true));
        Assert.False(AskAccess.IsPermissionDecline(true, new PreparedAnswer { Mode = "local" }, AccessScope.EngAll, true));   // absence
    }

    [Fact]
    public void LabUsers_MatchTheApisDevelopmentScheme()
    {
        foreach (var user in new[] { "samir", "priya", "tomas", "leah", "grace" })
            Assert.Equal(TestUsers.ScopeOf(user).Groups.Order(), LabUsers.Resolve(user).Groups.Order());
        Assert.Throws<Labs.LabUsageException>(() => LabUsers.Resolve("mallory"));
    }
}
