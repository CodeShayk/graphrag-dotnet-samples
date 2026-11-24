using System.Globalization;
using Contoso.Atlas.Core.Storage;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace Contoso.Atlas.Core.Embeddings.Neo4j;

/// <summary>
/// Vector indexes on Neo4j: a LIST&lt;FLOAT&gt; property on the node it describes, indexed with CREATE VECTOR INDEX and
/// searched with db.index.vector.queryNodes on 5.26 LTS, or the SEARCH clause on 2026.01 and later servers. Scores are
/// converted from (1 + cos) / 2 to cosine.
/// </summary>
public sealed class Neo4jVectorIndex(IDriver driver, IOptions<StorageOptions> options, IOptions<EmbeddingOptions>? embedding = null) : IVectorIndex
{
    private readonly StorageOptions _options = options.Value;
    private bool? _searchClause;   // decided once from dbms.components()

    // ---------------------------------------------------------------- Listing 10.3

    public static readonly string[] IndexStatements =
    [
        """
        CREATE VECTOR INDEX entity_embedding IF NOT EXISTS
        FOR (e:Entity) ON e.embedding
        OPTIONS { indexConfig: { `vector.dimensions`: 768, `vector.similarity_function`: 'cosine' } }
        """,
        """
        CREATE VECTOR INDEX text_unit_embedding IF NOT EXISTS
        FOR (u:TextUnit) ON u.embedding
        OPTIONS { indexConfig: { `vector.dimensions`: 768, `vector.similarity_function`: 'cosine' } }
        """,
        """
        CREATE VECTOR INDEX community_report_embedding IF NOT EXISTS
        FOR (r:CommunityReport) ON r.embedding
        OPTIONS { indexConfig: { `vector.dimensions`: 768, `vector.similarity_function`: 'cosine' } }
        """,
        // Chapter 20: the scoped descriptions of mixed entities, in their own index
        """
        CREATE VECTOR INDEX entity_scoped_embedding IF NOT EXISTS
        FOR (e:Entity) ON e.scopedEmbedding
        OPTIONS { indexConfig: { `vector.dimensions`: 768, `vector.similarity_function`: 'cosine' } }
        """,
    ];

    // written in batches through the UNWIND pattern from Chapter 9
    public const string EntityVectorWriteCypher = """
        UNWIND $rows AS row
        MATCH (e:Entity {id: row.id})
        SET e.embedding = row.vector,
            e.embeddingSpace = row.space,
            e.embeddingInputHash = row.inputHash
        RETURN count(e) AS written
        """;

    /// <summary>The vector write for any target; only the whitelisted label varies.</summary>
    public static string VectorWriteCypher(VectorTarget target) => target switch
    {
        VectorTarget.Entities => EntityVectorWriteCypher,
        VectorTarget.ScopedEntities => Scoped(EntityVectorWriteCypher),
        _ => EntityVectorWriteCypher.Replace("(e:Entity {", $"(e:{VectorTargets.Neo4jLabel(target)} {{", StringComparison.Ordinal),
    };

    /// <summary>Chapter 20: the same statement on the scoped properties (scopedEmbedding, scopedEmbeddingSpace, …).</summary>
    private static string Scoped(string cypher) =>
        cypher.Replace("e.embeddingInputHash", "e.scopedEmbeddingInputHash", StringComparison.Ordinal)
              .Replace("e.embeddingSpace", "e.scopedEmbeddingSpace", StringComparison.Ordinal)
              .Replace("e.embedding ", "e.scopedEmbedding ", StringComparison.Ordinal)
              .Replace("'entity_embedding'", "'entity_scoped_embedding'", StringComparison.Ordinal)
              .Replace("INDEX entity_embedding ", "INDEX entity_scoped_embedding ", StringComparison.Ordinal);

    // ---------------------------------------------------------------- Listing 10.4 (5.26 LTS) and 10.5 (2026.01+)

    public const string EntitySearchCypher = """
        CALL db.index.vector.queryNodes('entity_embedding', $candidates, $query)
        YIELD node AS e, score
        WHERE e.embeddingSpace = $space
        RETURN e.id AS id, e.name AS name, e.type AS type, score
        ORDER BY score DESC
        LIMIT $k
        """;

    public const string EntitySearchCypher2026 = """
        CYPHER 25
        MATCH (e:Entity)
          SEARCH e IN (VECTOR INDEX entity_embedding FOR $query LIMIT $k) SCORE AS score
        WHERE e.embeddingSpace = $space
        RETURN e.id AS id, e.name AS name, e.type AS type, score
        ORDER BY score DESC
        """;

    /// <summary>The search for a target on either server line; text units have no name or type.</summary>
    public static string SearchCypher(VectorTarget target, bool searchClause)
    {
        var cypher = searchClause ? EntitySearchCypher2026 : EntitySearchCypher;
        if (target == VectorTarget.ScopedEntities) return Scoped(cypher);        // Chapter 20
        return target == VectorTarget.Entities
            ? cypher
            : cypher.Replace("entity_embedding", VectorTargets.Neo4jIndex(target), StringComparison.Ordinal)
                    .Replace("MATCH (e:Entity)", $"MATCH (e:{VectorTargets.Neo4jLabel(target)})", StringComparison.Ordinal)
                    .Replace("e.name AS name, e.type AS type",
                        target == VectorTarget.CommunityReports ? "e.title AS name, null AS type" : "null AS name, null AS type",
                        StringComparison.Ordinal);   // a report's title stands in for the name
    }

    /// <summary>True for calendar-versioned servers from 2026.01 on, where the SEARCH clause replaces queryNodes.</summary>
    public static bool SupportsSearchClause(string serverVersion)
    {
        var parts = serverVersion.Split('.', '-');
        return parts.Length >= 2
               && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
               && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var month)
               && year >= 2026 && month >= 1;
    }

    public async Task EnsureIndexesAsync(CancellationToken ct)
    {
        foreach (var statement in IndexStatements)
            await driver.ExecutableQuery(statement)
                .WithConfig(new QueryConfig(database: _options.Neo4j.Database)).ExecuteAsync(ct);
        // The indexes fill in the background; wait before the first query.
        await driver.ExecutableQuery("CALL db.awaitIndexes(300)")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database)).ExecuteAsync(ct);
    }

    public async Task UpsertAsync(VectorTarget target, IReadOnlyList<VectorRecord> records, CancellationToken ct)
    {
        var cypher = VectorWriteCypher(target);
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        foreach (var batch in records.Chunk(_options.BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var rows = batch.Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id, ["vector"] = r.Vector, ["space"] = r.Space, ["inputHash"] = r.InputHash,
            }).ToList();
            long written = await session.ExecuteWriteAsync(async tx =>
            {
                IResultCursor cursor = await tx.RunAsync(cypher, new { rows });
                return (await cursor.SingleAsync())["written"].As<long>();
            });
            if (written != rows.Count)
                throw new InvalidOperationException(
                    $"Vector batch wrote {written} of {rows.Count} rows; a {VectorTargets.Neo4jLabel(target)} id is missing.");
        }
    }

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(
        VectorTarget target, float[] query, int k, EmbeddingSpace space, CancellationToken ct)
    {
        _searchClause ??= SupportsSearchClause(await ServerVersionAsync(ct));
        var result = await driver.ExecutableQuery(SearchCypher(target, _searchClause.Value))
            .WithParameters(new { candidates = 3 * k, k, query, space = space.ToString() })   // over-fetch: filters run after the index
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(ct);
        return [.. result.Result.Select(r => new VectorHit(
            r["id"].As<string>(), r["name"] as string, r["type"] as string,
            VectorScores.FromNeo4jCosine(r["score"].As<double>())))];
    }

    public async Task<IReadOnlyList<string>> GetSpacesAsync(VectorTarget target, CancellationToken ct)
    {
        var label = VectorTargets.Neo4jLabel(target);
        var result = await driver.ExecutableQuery(
                $"MATCH (n:{label}) WHERE n.{P(target, "embeddingSpace")} IS NOT NULL RETURN DISTINCT n.{P(target, "embeddingSpace")} AS space ORDER BY space")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(ct);
        return [.. result.Result.Select(r => r["space"].As<string>())];
    }

    public async Task<IReadOnlyDictionary<string, string>> GetInputHashesAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct)
    {
        var label = VectorTargets.Neo4jLabel(target);
        var result = await driver.ExecutableQuery(
                $"MATCH (n:{label}) WHERE n.{P(target, "embeddingSpace")} = $space RETURN n.id AS id, n.{P(target, "embeddingInputHash")} AS hash")
            .WithParameters(new { space = space.ToString() })
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(ct);
        return result.Result.ToDictionary(r => r["id"].As<string>(), r => r["hash"].As<string>(), StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<StoredVector>> ReadVectorsAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct)
    {
        var label = VectorTargets.Neo4jLabel(target);
        var result = await driver.ExecutableQuery(
                $"MATCH (n:{label}) WHERE n.{P(target, "embeddingSpace")} = $space RETURN n.id AS id, n.{P(target, "embedding")} AS vector ORDER BY id")
            .WithParameters(new { space = space.ToString() })
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(ct);
        return [.. result.Result.Select(r => new StoredVector(
            r["id"].As<string>(), [.. r["vector"].As<List<double>>().Select(x => (float)x)]))];
    }

    private static string P(VectorTarget target, string name) => VectorTargets.Neo4jProperty(target, name);

    private async Task<string> ServerVersionAsync(CancellationToken ct)
    {
        var result = await driver.ExecutableQuery("CALL dbms.components() YIELD versions RETURN versions[0] AS version")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(ct);
        return result.Result[0]["version"].As<string>();
    }

    // ---------------------------------------------------------------- Chapter 14: a stream in the current space

    public async IAsyncEnumerable<VectorHit> SearchAsync(VectorTarget target, ReadOnlyMemory<float> query, int k,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var space = (embedding?.Value ?? new EmbeddingOptions()).Space;
        foreach (var hit in await SearchAsync(target, query.ToArray(), k, space, ct))
            yield return hit;
    }
}
