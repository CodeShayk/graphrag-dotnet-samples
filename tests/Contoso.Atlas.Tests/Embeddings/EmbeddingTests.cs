using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Embeddings.Neo4j;
using Contoso.Atlas.Core.Embeddings.PostgreSql;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs.Chapter10;
using Contoso.Atlas.Tests.Fakes;
using Contoso.Atlas.Tests.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using Npgsql;

namespace Contoso.Atlas.Tests.Embeddings;

// Chapter 10: prefixed and capped inputs, the batcher's shape checks and normalization, embedding spaces and the guard,
// the digest check, score conversion, target whitelists, recall@k and the index statements for both stores.
public sealed class EmbeddingTests
{
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingInputs Inputs(int cap = 1400) =>
        new(Counter, Options.Create(new EmbeddingOptions { MaxInputTokens = cap }));

    private static readonly GraphEntity PaymentsGateway = new("service:payments-gateway", "PaymentsGateway", "SERVICE",
        "Payments Platform's gateway to Fabrikam Payments for card and payout calls; BillingService and CarrierPortal call it.",
        4, ["eng-all"], []);

    // ---------------------------------------------------------------- Listing 10.1

    [Fact]
    public void ForEntity_BuildsExample101()
    {
        Assert.Equal(
            "search_document: PaymentsGateway (SERVICE). Also called: pay-gw. Payments Platform's gateway to Fabrikam " +
            "Payments for card and payout calls; BillingService and CarrierPortal call it.",
            Inputs().ForEntity(PaymentsGateway, ["pay-gw"]));
    }

    [Fact]
    public void ForEntity_LeavesOutTheAliasLineWhenThereAreNone()
    {
        var input = Inputs().ForEntity(PaymentsGateway, []);
        Assert.StartsWith("search_document: PaymentsGateway (SERVICE). Payments Platform's", input);
        Assert.DoesNotContain("Also called", input);
    }

    [Fact]
    public void QueriesAndUnits_CarryTheirOwnPrefix()
    {
        var inputs = Inputs();
        Assert.Equal("search_query: pay-gw", inputs.ForQuery("  pay-gw \n"));
        var unit = new TextUnit("0123456789abcdef", "DOC-ADR-0023", 0, "ADR-0023 > Context\n\nText.", "h", 5, 0, [], null, null, "eng-all", "v");
        Assert.Equal("search_document: ADR-0023 > Context\n\nText.", inputs.ForTextUnit(unit));
    }

    [Fact]
    public void Cap_ThrowsInsteadOfTrimming()
    {
        var longQuestion = string.Join(' ', Enumerable.Repeat("certificate", 50));
        var ex = Assert.Throws<InvalidOperationException>(() => Inputs(cap: 20).ForQuery(longQuestion));
        Assert.Contains("exceeds the 20-token cap", ex.Message);
    }

    [Fact]
    public void InputHash_IsSha256OfTheExactInput()
    {
        var a = EmbeddingInputs.Hash("search_document: PaymentsGateway (SERVICE).");
        Assert.Equal(64, a.Length);
        Assert.Equal(a, EmbeddingInputs.Hash("search_document: PaymentsGateway (SERVICE)."));
        Assert.NotEqual(a, EmbeddingInputs.Hash("search_document: PaymentsGateway (SERVICE). "));
    }

    // ---------------------------------------------------------------- Listing 10.2

    private static EmbeddingBatcher Batcher(IEmbeddingGenerator<string, Embedding<float>> generator, int dimensions = 768) =>
        new(generator, Options.Create(new EmbeddingOptions { Dimensions = dimensions }), NullLogger<EmbeddingBatcher>.Instance);

    [Fact]
    public async Task Batcher_SendsBatchesOf32AndKeepsInputOrder()
    {
        var generator = new FakeEmbeddingGenerator();
        var inputs = Enumerable.Range(0, 70).Select(i => $"search_document: input {i}").ToList();

        var vectors = await Batcher(generator).EmbedAsync(inputs, Ct);

        Assert.Equal([32, 32, 6], generator.BatchSizes);
        Assert.Equal(70, vectors.Count);
        Assert.Equal(1f, System.Numerics.Tensors.TensorPrimitives.Dot(generator.Vector(inputs[41]), vectors[41]), 5);
    }

    [Fact]
    public async Task Batcher_RefusesAMissingVector()
    {
        var generator = new FakeEmbeddingGenerator { DropFromEachBatch = 1 };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Batcher(generator).EmbedAsync(["a", "b"], Ct));
        Assert.Contains("Sent 2 inputs, got 1 vectors", ex.Message);
    }

    [Fact]
    public async Task Batcher_RefusesTheWrongDimensions()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Batcher(new FakeEmbeddingGenerator(256)).EmbedAsync(["a"], Ct));
        Assert.Contains("Expected 768 dimensions, got 256", ex.Message);
    }

    [Fact]
    public async Task Batcher_NormalizesAndRejectsZeroVectors()
    {
        var scaled = new FixedGenerator(_ => [3f, 4f, 0f]);
        var vector = Assert.Single(await Batcher(scaled, 3).EmbedAsync(["x"], Ct));
        Assert.Equal([0.6f, 0.8f, 0f], vector);

        var zero = new FixedGenerator(_ => [0f, 0f, 0f]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Batcher(zero, 3).EmbedAsync(["x"], Ct));
    }

    private sealed class FixedGenerator(Func<string, float[]> vector) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(v => new Embedding<float>(vector(v)))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // ---------------------------------------------------------------- Listing 10.9 and the digest check

    [Fact]
    public void EmbeddingSpace_NamesModelDigestDimensionsAndPrefixes()
    {
        var options = new EmbeddingOptions { Digest = "0a109f422b47" };
        Assert.Equal("nomic-embed-text@0a109f422b47/768/nomic-task-v1", options.Space.ToString());
        Assert.NotEqual(options.Space, new EmbeddingOptions { Digest = "0a109f422b47", Dimensions = 256 }.Space);
    }

    [Fact]
    public async Task Guard_PassesOneSpaceAndRefusesAMixedIndex()
    {
        var current = new EmbeddingOptions { Digest = "0a109f422b47" }.Space;
        await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(new SpacesIndex([]), VectorTarget.Entities, current, Ct);
        await EmbeddingSpaceGuard.EnsureSingleSpaceAsync(new SpacesIndex([current.ToString()]), VectorTarget.Entities, current, Ct);

        var old = "nomic-embed-text@1111aaaa2222/768/nomic-task-v1";
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EmbeddingSpaceGuard.EnsureSingleSpaceAsync(new SpacesIndex([old, current.ToString()]), VectorTarget.TextUnits, current, Ct));
        Assert.Contains($"TextUnits holds vectors from {old}; re-embed before searching", ex.Message);
    }

    private sealed class SpacesIndex(IReadOnlyList<string> spaces) : IVectorIndex
    {
        public Task<IReadOnlyList<string>> GetSpacesAsync(VectorTarget target, CancellationToken ct) => Task.FromResult(spaces);
        public Task EnsureIndexesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task UpsertAsync(VectorTarget target, IReadOnlyList<VectorRecord> records, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<VectorHit>> SearchAsync(VectorTarget target, float[] query, int k, EmbeddingSpace space, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> GetInputHashesAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<StoredVector>> ReadVectorsAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<VectorHit> SearchAsync(VectorTarget target, ReadOnlyMemory<float> query, int k, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void DigestCheck_StopsTheStageOnAMissingOrMovedDigest()
    {
        var recorded = new EmbeddingOptions { Digest = "0a109f422b47" };
        EmbeddingDigestCheck.EnsureMatches("0A109F422B47", recorded);
        Assert.Contains("re-embed", Assert.Throws<InvalidOperationException>(() => EmbeddingDigestCheck.EnsureMatches("ffff0000aaaa", recorded)).Message);
        Assert.Contains("Atlas__Embedding__Digest=0a109f422b47",
            Assert.Throws<InvalidOperationException>(() => EmbeddingDigestCheck.EnsureMatches("0a109f422b47", new EmbeddingOptions())).Message);
        Assert.Contains("ollama pull", Assert.Throws<InvalidOperationException>(() => EmbeddingDigestCheck.EnsureMatches(null, recorded)).Message);
    }

    // ---------------------------------------------------------------- scores, targets and statements

    [Fact]
    public void Scores_BecomeCosineOnBothBackends()
    {
        Assert.Equal(1.0, VectorScores.FromNeo4jCosine(1.0), 12);
        Assert.Equal(0.0, VectorScores.FromNeo4jCosine(0.5), 12);
        Assert.Equal(0.8, VectorScores.FromPgVectorDistance(0.2), 12);
        Assert.Equal(-1.0, VectorScores.FromPgVectorDistance(2.0), 12);
    }

    [Fact]
    public void Targets_MapToWhitelistedNames()
    {
        Assert.Equal("Entity", VectorTargets.Neo4jLabel(VectorTarget.Entities));
        Assert.Equal("text_unit_embedding", VectorTargets.Neo4jIndex(VectorTarget.TextUnits));
        Assert.Equal("text_units", VectorTargets.Table(VectorTarget.TextUnits));
        Assert.Throws<ArgumentOutOfRangeException>(() => VectorTargets.Table((VectorTarget)42));
    }

    [Fact]
    public void Neo4jStatements_UseCreateVectorIndexAndAMatchedWrite()
    {
        Assert.All(Neo4jVectorIndex.IndexStatements, s =>
        {
            Assert.StartsWith("CREATE VECTOR INDEX", s);
            Assert.Contains("`vector.dimensions`: 768, `vector.similarity_function`: 'cosine'", s);
        });
        Assert.Contains("MATCH (e:Entity {id: row.id})", Neo4jVectorIndex.EntityVectorWriteCypher);
        Assert.Contains("MATCH (e:TextUnit {id: row.id})", Neo4jVectorIndex.VectorWriteCypher(VectorTarget.TextUnits));
        Assert.Contains("RETURN count(e) AS written", Neo4jVectorIndex.VectorWriteCypher(VectorTarget.TextUnits));
    }

    [Theory]
    [InlineData("5.26.12", false)]
    [InlineData("2025.10.1", false)]
    [InlineData("2026.01.0", true)]
    [InlineData("2026.04.2", true)]
    public void Neo4jSearch_UsesQueryNodesUntil2026(string version, bool searchClause)
    {
        Assert.Equal(searchClause, Neo4jVectorIndex.SupportsSearchClause(version));
        var cypher = Neo4jVectorIndex.SearchCypher(VectorTarget.Entities, searchClause);
        Assert.Contains(searchClause ? "SEARCH e IN (VECTOR INDEX entity_embedding" : "db.index.vector.queryNodes('entity_embedding', $candidates, $query)", cypher);
        Assert.Contains("WHERE e.embeddingSpace = $space", cypher);
        Assert.Contains("db.index.vector.queryNodes('text_unit_embedding'", Neo4jVectorIndex.SearchCypher(VectorTarget.TextUnits, false));
    }

    [Fact]
    public void PgVectorStatements_EnableTheExtensionAndOrderAscendingByCosineDistance()
    {
        var sql = PostgresVectorIndex.VectorsSql;
        Assert.Contains("CREATE EXTENSION IF NOT EXISTS vector;", sql);
        Assert.Contains("ADD COLUMN IF NOT EXISTS embedding vector(768)", sql);
        Assert.Contains("ON entities USING hnsw (embedding vector_cosine_ops)", sql);
        Assert.Contains("ON text_units USING hnsw (embedding vector_cosine_ops)", sql);

        foreach (var query in new[] { PostgresVectorIndex.EntitySearchSql, PostgresVectorIndex.SeedsWithRelationshipsSql, PostgresVectorIndex.SearchSql(VectorTarget.TextUnits) })
        {
            Assert.Contains("ORDER BY embedding <=> @query", query);
            Assert.DoesNotContain("<=> @query DESC", query);
            Assert.DoesNotContain("<->", query);
        }
        Assert.Contains("FROM text_units", PostgresVectorIndex.SearchSql(VectorTarget.TextUnits));
    }

    [Fact]
    public void AddAtlasGraphStore_RegistersTheVectorIndexAndAPgvectorDataSource()
    {
        static IServiceProvider Build(params (string, string)[] settings) => new ServiceCollection()
            .AddAtlasGraphStore(new ConfigurationBuilder().AddInMemoryCollection(
                settings.Select(s => new KeyValuePair<string, string?>(s.Item1, s.Item2))).Build())
            .BuildServiceProvider();

        var neo4j = Build(("Atlas:Storage:Neo4j:User", "u"), ("Atlas:Storage:Neo4j:Password", "p"));
        Assert.IsType<Neo4jVectorIndex>(neo4j.GetRequiredService<IVectorIndex>());

        var postgres = Build(("Atlas:Storage:Provider", "PostgreSql"), ("Atlas:Storage:PostgreSql:ConnectionString", "Host=localhost"));
        Assert.IsType<PostgresVectorIndex>(postgres.GetRequiredService<IVectorIndex>());
        Assert.NotNull(postgres.GetRequiredService<NpgsqlDataSource>());
    }

    [Fact]
    public void AddAtlasEmbeddings_BindsTheCapAndTakesTheModelFromModels()
    {
        var services = new ServiceCollection().AddLogging().AddAtlasEmbeddings(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Atlas:Models:Embedding"] = "nomic-embed-text:v1.5",
                ["Atlas:Embedding:MaxInputTokens"] = "1200",
                ["Atlas:Embedding:Digest"] = "0a109f422b47",
            }).Build()).BuildServiceProvider();

        var options = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        Assert.Equal(1200, options.MaxInputTokens);
        Assert.Equal(32, options.BatchSize);
        Assert.Equal("nomic-embed-text:v1.5@0a109f422b47/768/nomic-task-v1", options.Space.ToString());
        Assert.NotNull(services.GetRequiredService<EmbeddingBatcher>());
        Assert.NotNull(services.GetRequiredService<EmbeddingInputs>());
    }

    // ---------------------------------------------------------------- the recall lab's reference

    [Fact]
    public void Recall_IsTheShareOfTheExactTopKTheIndexReturned()
    {
        StoredVector V(string id, params float[] v) => new(id, v);
        var stored = new[] { V("a", 1, 0), V("b", 0.9f, 0.1f), V("c", 0, 1), V("d", -1, 0) };
        float[] query = [1, 0];

        var exact = RecallAtK.ExactTopK(query, stored, 2);
        Assert.Equal(["a", "b"], exact);
        Assert.Equal(1.0, RecallAtK.Recall(["b", "a"], exact, 2));
        Assert.Equal(0.5, RecallAtK.Recall(["a", "c"], exact, 2));
        Assert.Equal(0.75, RecallAtK.Recall(["a", "b", "c"], RecallAtK.ExactTopK(query, stored, 10), 10));   // 4 stored: ÷ 4
        Assert.Equal(4, RecallAtK.Rank(query, stored, "d"));
        Assert.Null(RecallAtK.Rank(query, stored, "zz"));
    }

    // ---------------------------------------------------------------- live round trips

    private static async Task VectorsRoundTripAsync(string provider)
    {
        await using var services = await LiveStore.ConnectAsync(provider, Ct);
        var store = services.GetRequiredService<IGraphStore>();
        var index = services.GetRequiredService<IVectorIndex>();
        try
        {
            await index.EnsureIndexesAsync(Ct);
            await store.UpsertEntitiesAsync(
            [
                new("test:alpha", "Alpha", "SERVICE", "", 0, ["eng-all"], []),
                new("test:beta", "Beta", "SERVICE", "", 0, ["eng-all"], []),
            ], Ct);
            var space = "test-space@000000000000/768/nomic-task-v1";
            float[] Unit(int hot) { var v = new float[768]; v[hot] = 1; return v; }
            await index.UpsertAsync(VectorTarget.Entities,
                [new("test:alpha", Unit(0), space, "h1"), new("test:beta", Unit(1), space, "h2")], Ct);

            var query = new EmbeddingSpace("test-space", "000000000000", 768, "nomic-task-v1");
            var hits = await index.SearchAsync(VectorTarget.Entities, Unit(0), 2, query, Ct);
            Assert.Equal("test:alpha", hits[0].Id);
            Assert.Equal(1.0, hits[0].Similarity, 3);
            Assert.Equal("h2", (await index.GetInputHashesAsync(VectorTarget.Entities, query, Ct))["test:beta"]);
            Assert.Contains(space, await index.GetSpacesAsync(VectorTarget.Entities, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                index.UpsertAsync(VectorTarget.Entities, [new("test:missing", Unit(2), space, "h3")], Ct));
        }
        finally
        {
            await LiveCleanup.RemoveTestEntitiesAsync(services, provider, Ct);
        }
    }

    [Fact]
    [Trait("Category", "RequiresNeo4j")]
    public Task Neo4j_WritesSearchesAndRefusesAMissingId() => VectorsRoundTripAsync("Neo4j");

    [Fact]
    [Trait("Category", "RequiresPostgres")]
    public Task PostgreSql_WritesSearchesAndRefusesAMissingId() => VectorsRoundTripAsync("PostgreSql");
}
