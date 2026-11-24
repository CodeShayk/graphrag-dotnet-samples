using System.Globalization;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter09;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Resolved = Contoso.Atlas.Core.Resolution;

namespace Contoso.Atlas.Tests.Storage;

// Chapter 9: the storage contract, backend selection, idempotent statements, mapping Chapter 8's graph, neighbourhood
// expansion, whitelisted diagnostics, the load-twice comparison and the Q1 diff. Live round trips need a database.
public sealed class StorageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IServiceProvider Services(params (string Key, string Value)[] settings) =>
        new ServiceCollection()
            .AddAtlasGraphStore(new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
                .Build())
            .BuildServiceProvider();

    // ---------------------------------------------------------------- registration (Listing 9.2)

    [Fact]
    public void AddAtlasGraphStore_DefaultsToNeo4j()
    {
        var services = Services(("Atlas:Storage:Neo4j:User", "neo4j"), ("Atlas:Storage:Neo4j:Password", "not-a-real-password"));
        Assert.IsType<Neo4jGraphStore>(services.GetRequiredService<IGraphStore>());
    }

    [Fact]
    public void AddAtlasGraphStore_SelectsPostgreSql()
    {
        var services = Services(("Atlas:Storage:Provider", "PostgreSql"),
            ("Atlas:Storage:PostgreSql:ConnectionString", "Host=localhost;Database=atlas;Username=postgres"));
        Assert.IsType<PostgresGraphStore>(services.GetRequiredService<IGraphStore>());
    }

    [Fact]
    public void AddAtlasGraphStore_RejectsAnUnknownProviderAtStartup()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Services(("Atlas:Storage:Provider", "Neo4J ")));
        Assert.Contains("must be Neo4j or PostgreSql", ex.Message);
    }

    [Theory]
    [InlineData("Neo4j", "Atlas:Storage:Neo4j:Password")]
    [InlineData("PostgreSql", "Atlas:Storage:PostgreSql:ConnectionString")]
    public void MissingSecrets_FailWithWhereToSetThem(string provider, string key)
    {
        var services = Services(("Atlas:Storage:Provider", provider));
        var ex = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IGraphStore>());
        Assert.Contains(key, ex.Message);
        Assert.Contains("user-secrets", ex.Message);
    }

    [Fact]
    public void StorageOptions_BindBatchSizeAndNeo4jSettings()
    {
        var services = Services(("Atlas:Storage:BatchSize", "250"), ("Atlas:Storage:Neo4j:Database", "atlas"),
            ("Atlas:Storage:Neo4j:User", "u"), ("Atlas:Storage:Neo4j:Password", "p"));
        var o = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        Assert.Equal(250, o.BatchSize);
        Assert.Equal("atlas", o.Neo4j.Database);
        Assert.Equal("bolt://localhost:7687", o.Neo4j.Uri);
    }

    // ---------------------------------------------------------------- idempotent statements (Listings 9.4, 9.5, 9.10)

    [Fact]
    public void Neo4jSchema_CreatesTheThreeConstraintsAndTheTypeIndex()
    {
        Assert.Equal(["document_id", "text_unit_id", "entity_id"], Neo4jGraphStore.ConstraintNames.Take(3));
        Assert.All(Neo4jGraphStore.Schema, s => Assert.Contains("IF NOT EXISTS", s));
        Assert.Contains(Neo4jGraphStore.Schema, s => s.Contains("FOR (e:Entity) ON (e.type)"));
    }

    [Fact]
    public void RelationshipUpsert_MatchesEndpointsMergesOnKindAndAssignsTheWeight()
    {
        var cypher = Neo4jGraphStore.UpsertRelationshipsCypher;
        Assert.Contains("MATCH (a:Entity {id: row.sourceId})", cypher);
        Assert.Contains("MATCH (b:Entity {id: row.targetId})", cypher);
        Assert.Contains("MERGE (a)-[r:RELATED {kind: row.kind}]->(b)", cypher);
        Assert.Contains("r.weight = row.weight", cypher);
        Assert.DoesNotContain("r.weight +", cypher);
        Assert.Contains("RETURN count(r) AS written", cypher);

        var sql = PostgresGraphStore.UpsertRelationshipsSql;
        Assert.Contains("ON CONFLICT (source_id, target_id, kind) DO UPDATE", sql);
        Assert.Contains("DISTINCT ON (source_id, target_id, kind)", sql);
        Assert.Matches(@"weight\s+= EXCLUDED\.weight", sql);
        Assert.DoesNotContain("relationships.weight +", sql);
    }

    [Fact]
    public void NoStoreStatement_UsesAWholePatternMerge()
    {
        var wholePattern = new Regex(@"MERGE\s*\(\w+:\w+\s*\{[^}]*\}\)\s*-");
        foreach (var cypher in new[]
                 {
                     Neo4jGraphStore.UpsertDocumentsCypher, Neo4jGraphStore.UpsertTextUnitsCypher,
                     Neo4jGraphStore.UpsertEntitiesCypher, Neo4jGraphStore.UpsertMentionsCypher,
                     Neo4jGraphStore.UpsertRelationshipsCypher,
                 })
            Assert.DoesNotMatch(wholePattern, cypher);
        Assert.Matches(wholePattern, TrapLab.WholePatternMergeCypher);   // the trap is the one place it appears
    }

    [Fact]
    public void PostgresSchema_KeysEveryTableAsTable91Says()
    {
        var schema = PostgresGraphStore.SchemaSql;
        Assert.Contains("PRIMARY KEY (source_id, target_id, kind)", schema);
        Assert.Contains("PRIMARY KEY (text_unit_id, entity_id)", schema);
        Assert.Contains("document_id     text NOT NULL REFERENCES documents (id) ON DELETE CASCADE", schema);
        Assert.Contains("CREATE INDEX IF NOT EXISTS mentions_entity      ON mentions (entity_id);", schema);
        Assert.Contains("CREATE INDEX IF NOT EXISTS relationships_target ON relationships (target_id);", schema);
        Assert.Contains("CREATE INDEX IF NOT EXISTS text_units_document  ON text_units (document_id);", schema);
        Assert.DoesNotContain("CREATE TABLE documents", schema);   // every table is IF NOT EXISTS
    }

    [Fact]
    public void ProvenanceQueries_AreTheSameThreeStepsWithAParameter()
    {
        Assert.Contains("MATCH (e:Entity {id: $entityId})<-[:MENTIONS]-(u:TextUnit)<-[:HAS_CHUNK]-(d:Document)", Neo4jGraphStore.ProvenanceCypher);
        Assert.Contains("WHERE m.entity_id = @entityId", PostgresGraphStore.ProvenanceSql);
    }

    [Fact]
    public void Neo4jDates_RoundTripInTheInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");   // Buddhist calendar: the year would read 2568
            var date = new DateOnly(2025, 7, 1);
            var text = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Assert.Equal("2025-07-01", text);
            Assert.Equal(date, Neo4jGraphStore.ParseDate(text));
            Assert.Null(Neo4jGraphStore.ParseDate(null));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // ---------------------------------------------------------------- mapping Chapter 8's graph

    private static Resolved.ResolvedGraph ChapterEightGraph() => new(
        [
            new("service:payments-gateway", "PaymentsGateway", "SERVICE", "Gateway to Fabrikam.", ["PaymentsGateway", "pay-gw"], 2,
                ["eng-all"], false, ["u2", "u1"], ["DOC-ADR-0023"], 3),
            new("vendor:fabrikam-payments", "Fabrikam Payments", "VENDOR", "Card processor.", ["Fabrikam Payments"], 1,
                ["eng-all", "fin-eng-restricted"], true, ["u1", "u9"], ["DOC-ADR-0023", "DOC-CTR-FABRIKAM-2024"], 2),
            new("team:payments-platform", "Payments Platform", "TEAM", "Owns the gateway.", ["Payments Platform"], 1,
                ["eng-all"], true, ["u3"], ["DOC-ADR-0023"], 1),
        ],
        [
            new("service:payments-gateway", "vendor:fabrikam-payments", "", "Calls Fabrikam.", 7, ["u2", "u1"], ["eng-all"], false),
            new("team:payments-platform", "service:payments-gateway", "OWNS", "Owns it.", 10, ["u3"], ["eng-all"], false,
                new DateOnly(2025, 7, 1), null, true, new DateOnly(2025, 8, 1), null),
        ],
        0);

    [Fact]
    public void Mapping_KeepsIdsKindsDatesAndWeights()
    {
        var mapped = ResolvedGraphMapping.ToStorage(ChapterEightGraph(), new HashSet<string> { "u1", "u2", "u3" });

        Assert.Equal(["service:payments-gateway", "team:payments-platform", "vendor:fabrikam-payments"], mapped.Entities.Select(e => e.Id));
        var owns = Assert.Single(mapped.Relationships, r => r.Kind == "OWNS");
        Assert.Equal(new DateOnly(2025, 7, 1), owns.ValidFrom);
        Assert.Null(owns.ValidTo);
        var link = Assert.Single(mapped.Relationships, r => r.Kind == "");
        Assert.Equal(7, link.Weight);
        Assert.Equal(["u1", "u2"], link.TextUnitIds);
    }

    [Fact]
    public void Mapping_BuildsMentionsFromLoadedUnitsOnly()
    {
        var mapped = ResolvedGraphMapping.ToStorage(ChapterEightGraph(), new HashSet<string> { "u1", "u2", "u3" });

        Assert.Contains(new MentionEdge("u1", "vendor:fabrikam-payments"), mapped.Mentions);
        Assert.DoesNotContain(mapped.Mentions, m => m.TextUnitId == "u9");
        Assert.Equal(1, mapped.SkippedMentions);
        Assert.Equal(mapped.Mentions.Count, mapped.Mentions.Distinct().Count());
    }

    [Fact]
    public void Mapping_CarriesChapterSevenFlagsAndAclGroups()
    {
        var flags = new Dictionary<string, IReadOnlyList<string>> { ["u9"] = ["unit:instruction-like"], ["u1"] = [] };
        var mapped = ResolvedGraphMapping.ToStorage(ChapterEightGraph(), new HashSet<string> { "u1" }, flags);

        var vendor = mapped.Entities.Single(e => e.Id == "vendor:fabrikam-payments");
        Assert.Equal(["unit:instruction-like"], vendor.Flags);
        Assert.Equal(["eng-all", "fin-eng-restricted"], vendor.AclGroups);
        Assert.Equal([ResolvedGraphMapping.FlaggedWithoutDetail], mapped.Entities.Single(e => e.Id == "team:payments-platform").Flags);
        Assert.Empty(mapped.Entities.Single(e => e.Id == "service:payments-gateway").Flags);
    }

    // ---------------------------------------------------------------- neighbourhood expansion

    private static readonly GraphEntity[] Entities =
    [
        new("vendor:fabrikam-payments", "Fabrikam Payments", "VENDOR", "", 3, ["eng-all"], []),
        new("service:payments-gateway", "PaymentsGateway", "SERVICE", "", 4, ["eng-all"], []),
        new("service:refund-worker", "RefundWorker", "SERVICE", "", 2, ["eng-all"], []),
        new("service:billing-service", "BillingService", "SERVICE", "", 2, ["eng-all"], []),
        new("service:carrier-portal", "CarrierPortal", "SERVICE", "", 1, ["eng-all"], []),
        new("incident:pm-2025-014", "PM-2025-014", "INCIDENT", "", 1, ["eng-all"], []),
        new("team:payments-platform", "Payments Platform", "TEAM", "", 1, ["eng-all"], []),
    ];

    private static GraphRelationship Rel(string a, string b, double weight, string kind = "") =>
        new(a, b, kind, "", weight, ["u1"], null, null);

    private static readonly GraphRelationship[] Relationships =
    [
        Rel("service:payments-gateway", "vendor:fabrikam-payments", 9),
        Rel("service:refund-worker", "vendor:fabrikam-payments", 5),
        Rel("incident:pm-2025-014", "vendor:fabrikam-payments", 8),
        Rel("service:billing-service", "service:payments-gateway", 4),
        Rel("service:carrier-portal", "service:payments-gateway", 3),
        Rel("team:payments-platform", "service:payments-gateway", 10, "OWNS"),
    ];

    private static Task<Neighbourhood> Expand(NeighbourhoodQuery query) =>
        NeighbourhoodExpander.ExpandAsync(query,
            (ids, _) => Task.FromResult<IReadOnlyList<GraphEntity>>([.. Entities.Where(e => ids.Contains(e.Id))]),
            (ids, _) => Task.FromResult<IReadOnlyList<GraphRelationship>>(
                [.. Relationships.Where(r => ids.Contains(r.SourceId) || ids.Contains(r.TargetId))]),
            Ct);

    [Fact]
    public async Task Neighbourhood_WalksBothDirectionsAndFiltersByType()
    {
        var result = await Expand(new NeighbourhoodQuery(["vendor:fabrikam-payments"], 2, new HashSet<string> { "SERVICE" }, 10));

        Assert.Equal(
            ["service:billing-service", "service:carrier-portal", "service:payments-gateway", "service:refund-worker", "vendor:fabrikam-payments"],
            result.Entities.Select(e => e.Id));
        Assert.DoesNotContain(result.Relationships, r => r.Kind == "OWNS");
    }

    [Fact]
    public async Task Neighbourhood_CapsRelationshipsPerEntityHeaviestFirst()
    {
        var result = await Expand(new NeighbourhoodQuery(["service:payments-gateway"], 1, new HashSet<string>(), 2));

        Assert.Equal(2, result.Relationships.Count);
        Assert.Contains(result.Relationships, r => r.Kind == "OWNS");                            // weight 10
        Assert.Contains(result.Relationships, r => r.TargetId == "vendor:fabrikam-payments");   // weight 9
    }

    [Fact]
    public async Task Neighbourhood_IgnoresUnknownSeeds()
    {
        var result = await Expand(new NeighbourhoodQuery(["service:nope"], 2, new HashSet<string>(), 10));
        Assert.Empty(result.Entities);
        Assert.Empty(result.Relationships);
    }

    [Fact]
    public void RelationshipKey_UsesSourceTargetAndKind()
    {
        var key = RelationshipKey.Of(Rel("team:payments-platform", "service:payments-gateway", 1, "OWNS"));
        Assert.Equal("team:payments-platform|service:payments-gateway|OWNS", key.ToString());
        Assert.Equal(key, RelationshipKey.Parse(key.ToString()));
        Assert.Equal("", RelationshipKey.Parse("a|b|").Kind);
        Assert.Throws<FormatException>(() => RelationshipKey.Parse("a|b"));
    }

    // ---------------------------------------------------------------- lab logic (Listing 9.16, load --twice, q1 diff)

    [Theory]
    [InlineData("Entity) DETACH DELETE n //")]
    [InlineData("entity")]
    [InlineData("User")]
    public async Task GraphCounts_RefusesAnythingButAnAtlasLabel(string label)
    {
        var counts = new GraphCounts(null!, Options.Create(new StorageOptions()));   // the driver is never reached
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => counts.CountNodesAsync(label, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => counts.CountRelationshipsAsync(label, Ct));
    }

    [Fact]
    public async Task PostgresGraphCounts_RefusesAnythingButAnAtlasTable()
    {
        var counts = new PostgresGraphCounts(null!);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => counts.CountRowsAsync("pg_authid", Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => counts.CountRowsAsync("entities; DROP TABLE entities", Ct));
    }

    [Fact]
    public void LoadSnapshot_CatchesADoubledWeightThatCountsMiss()
    {
        IReadOnlyList<(string, long)> counts = [("Entity", 3), ("RELATED", 2)];
        var first = new LoadSnapshot(counts, 17.0000001);
        Assert.True(first.Matches(new LoadSnapshot([("Entity", 3), ("RELATED", 2)], 17.0000004)));   // same to six decimals
        Assert.False(first.Matches(new LoadSnapshot(counts, 34)));                                    // incremented weights
        Assert.False(first.Matches(new LoadSnapshot([("Entity", 4), ("RELATED", 2)], 17)));
        Assert.Contains("sum(weight) 17.000000", first.ToString());
    }

    [Fact]
    public void Q1Diff_ComparesSourceListsAsSets()
    {
        IReadOnlyList<Q1Row> neo4j =
        [
            new("PaymentsGateway", 1, "Payments Platform", "Dana Whitfield", ["DOC-WIKI-0088", "DOC-ADR-0023"]),
            new("RefundWorker", 1, "Finance Engineering", "Priya Raman", ["DOC-RB-refund-worker"]),
        ];
        IReadOnlyList<Q1Row> postgres =
        [
            new("PaymentsGateway", 1, "Payments Platform", "Dana Whitfield", ["DOC-ADR-0023", "DOC-WIKI-0088"]),
            new("RefundWorker", 1, "Finance Engineering", "Priya Raman", ["DOC-RB-refund-worker"]),
        ];
        Assert.Empty(Q1Diff.Compare(neo4j, postgres, "Neo4j", "PostgreSql"));

        var differs = Q1Diff.Compare(neo4j, [postgres[0], new("CarrierPortal", 2, "Customer Experience", null, ["DOC-RB-carrier-portal"])], "Neo4j", "PostgreSql");
        Assert.Contains(differs, d => d.StartsWith("only in Neo4j: RefundWorker"));
        Assert.Contains(differs, d => d.StartsWith("only in PostgreSql: CarrierPortal"));
    }

    [Fact]
    public void Q1Queries_AreParameterizedUndirectedServiceOnlyAndDepthLimited()
    {
        var folder = Path.Combine(LabPaths.RepositoryRoot, "chapters", "Chapter09-Storing-the-Graph", "Queries");
        var cypher = File.ReadAllText(Path.Combine(folder, "q1.cypher"));
        var sql = File.ReadAllText(Path.Combine(folder, "q1.sql"));

        Assert.Contains("MATCH (v:Entity {id: $vendorId})", cypher);
        Assert.Contains("(v)-[:RELATED*1..2]-(s:Entity)", cypher);                 // no arrow: direction ignored
        Assert.Contains("all(n IN nodes(p)[1..] WHERE n.type = 'SERVICE')", cypher);
        Assert.Contains("all(r IN relationships(p) WHERE r.kind = '')", cypher);
        Assert.Contains("o.validTo IS NULL", cypher);

        Assert.Contains("@vendorId::text", sql);
        Assert.Contains("WHERE w.depth < 2", sql);
        Assert.Contains("NOT (e.b = ANY (w.path))", sql);
        Assert.Contains("n.type = 'SERVICE'", sql);
        Assert.Contains("o.valid_to IS NULL", sql);
        Assert.DoesNotContain("fabrikam", sql + cypher, StringComparison.OrdinalIgnoreCase);   // the vendor is a parameter
    }

    // ---------------------------------------------------------------- live round trips

    private static readonly Document[] TestDocuments =
    [
        new("DOC-TEST-A", "a.md", SourceFormat.Markdown, "Test A", new DateOnly(2025, 3, 1), "eng-all", "hash-a", [], new Dictionary<string, string>()),
        new("DOC-TEST-B", "b.md", SourceFormat.Markdown, "Test B", null, "fin-eng-restricted", "hash-b", [], new Dictionary<string, string>()),
    ];

    private static readonly TextUnit[] TestUnits =
    [
        new("test0000000000a0", "DOC-TEST-A", 0, "Alpha calls Beta.", "h1", 4, 0, ["Intro"], null, null, "eng-all", "test"),
        new("test0000000000a1", "DOC-TEST-A", 1, "Beta calls Gamma.", "h2", 4, 0, ["Intro"], null, null, "eng-all", "test"),
        new("test0000000000b0", "DOC-TEST-B", 0, "Gamma has terms.", "h3", 4, 0, [], 1, 2, "fin-eng-restricted", "test"),
    ];

    private static readonly GraphEntity[] TestEntities =
    [
        new("test:alpha", "Alpha", "SERVICE", "A.", 1, ["eng-all"], []),
        new("test:beta", "Beta", "SERVICE", "B.", 2, ["eng-all"], []),
        new("test:gamma", "Gamma", "VENDOR", "C.", 1, ["eng-all", "fin-eng-restricted"], ["unit:instruction-like"]),
    ];

    private static readonly GraphRelationship[] TestRelationships =
    [
        new("test:alpha", "test:beta", "", "Alpha calls Beta.", 3.5, ["test0000000000a0"], null, null),
        new("test:beta", "test:gamma", "", "Beta calls Gamma.", 2.25, ["test0000000000a1", "test0000000000b0"], null, null),
        new("test:alpha", "test:beta", "OWNS", "Dated.", 10, ["test0000000000a0"], new DateOnly(2025, 7, 1), null),
    ];

    private static readonly MentionEdge[] TestMentions =
    [
        new("test0000000000a0", "test:alpha"), new("test0000000000a0", "test:beta"),
        new("test0000000000a1", "test:beta"), new("test0000000000a1", "test:gamma"), new("test0000000000b0", "test:gamma"),
    ];

    private static async Task LoadAsync(IGraphStore store)
    {
        await store.UpsertDocumentsAsync(TestDocuments, Ct);
        await store.UpsertTextUnitsAsync(TestUnits, Ct);
        await store.UpsertEntitiesAsync(TestEntities, Ct);
        await store.UpsertMentionsAsync(TestMentions, Ct);
        await store.UpsertRelationshipsAsync(TestRelationships, Ct);
    }

    private static async Task RoundTripAsync(string provider)
    {
        await using var services = await LiveStore.ConnectAsync(provider, Ct);
        var store = services.GetRequiredService<IGraphStore>();
        try
        {
            await LoadAsync(store);
            await LoadAsync(store);   // idempotent: the second load changes nothing

            var neighbourhood = await store.GetNeighbourhoodAsync(new NeighbourhoodQuery(["test:alpha"], 2, new HashSet<string>(), 10), Ct);
            Assert.Equal(["test:alpha", "test:beta", "test:gamma"], neighbourhood.Entities.Select(e => e.Id));
            Assert.Equal(3, neighbourhood.Relationships.Count);
            Assert.Equal(3.5, neighbourhood.Relationships.Single(r => r.Kind == "" && r.SourceId == "test:alpha").Weight);
            Assert.Equal(new DateOnly(2025, 7, 1), neighbourhood.Relationships.Single(r => r.Kind == "OWNS").ValidFrom);

            var provenance = await store.GetProvenanceAsync("test:gamma", Ct);
            Assert.Equal(["DOC-TEST-A", "DOC-TEST-B"], provenance.Select(p => p.DocumentId));
            Assert.Equal("fin-eng-restricted", provenance[1].AclGroup);

            var deleted = await store.DeleteDocumentAsync("DOC-TEST-A", Ct);
            Assert.Equal(["test0000000000a0", "test0000000000a1"], deleted.RemovedTextUnitIds);
            Assert.Equal(["test:alpha", "test:beta"], deleted.OrphanedEntityIds);
            Assert.Contains(new RelationshipKey("test:alpha", "test:beta", ""), deleted.OrphanedRelationships);
            Assert.DoesNotContain(new RelationshipKey("test:beta", "test:gamma", ""), deleted.OrphanedRelationships);
        }
        finally
        {
            await store.DeleteDocumentAsync("DOC-TEST-A", Ct);
            await store.DeleteDocumentAsync("DOC-TEST-B", Ct);
            await LiveCleanup.RemoveTestEntitiesAsync(services, provider, Ct);
        }
    }

    [Fact]
    [Trait("Category", "RequiresNeo4j")]
    public Task Neo4j_LoadsTwiceIdempotentlyAndWalksProvenance() => RoundTripAsync("Neo4j");

    [Fact]
    [Trait("Category", "RequiresPostgres")]
    public Task PostgreSql_LoadsTwiceIdempotentlyAndWalksProvenance() => RoundTripAsync("PostgreSql");
}
