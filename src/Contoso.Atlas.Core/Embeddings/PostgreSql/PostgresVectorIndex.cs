using Contoso.Atlas.Core.Storage;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Npgsql;
using Pgvector;

namespace Contoso.Atlas.Core.Embeddings.PostgreSql;

/// <summary>One row of Listing 10.7: a seed entity and one of its relationships (null when it has none).</summary>
public sealed record SeedRelationshipRow(
    string Id, string Name, string Type, double Similarity, string? Kind, double? Weight, string? NeighbourId);

/// <summary>
/// Vector columns and HNSW indexes on PostgreSQL with pgvector. Searches run in a transaction with
/// SET LOCAL hnsw.ef_search = 100, order ascending by cosine distance (&lt;=&gt;) and return 1 − distance.
/// The data source must be built with UseVector() (AddAtlasGraphStore does this).
/// </summary>
public sealed class PostgresVectorIndex(NpgsqlDataSource dataSource, IOptions<StorageOptions> options, IOptions<EmbeddingOptions>? embedding = null) : IVectorIndex
{
    public const int EfSearch = 100;
    private readonly StorageOptions _options = options.Value;

    public static string VectorsSql => SqlResource.Read("Embeddings/PostgreSql/vectors.sql");

    // ---------------------------------------------------------------- Listing 10.7

    public const string SeedsWithRelationshipsSql = """
        WITH seeds AS (
          SELECT id, name, type, embedding <=> @query AS distance
          FROM entities
          WHERE embedding_space = @space
          ORDER BY embedding <=> @query
          LIMIT @k
        )
        SELECT s.id, s.name, s.type, s.distance,
               r.kind, r.weight,
               CASE WHEN r.source_id = s.id THEN r.target_id ELSE r.source_id END AS neighbour_id
        FROM seeds s
        LEFT JOIN relationships r ON r.source_id = s.id OR r.target_id = s.id
        ORDER BY s.distance, r.weight DESC NULLS LAST;
        """;

    public const string EntitySearchSql = """
        SELECT id, name, type, embedding <=> @query AS distance
        FROM entities
        WHERE embedding_space = @space
        ORDER BY embedding <=> @query
        LIMIT @k;
        """;

    /// <summary>
    /// The search for a target; only whitelisted names vary. Text units have no name or type, and a report returns its
    /// title as the name.
    /// </summary>
    public static string SearchSql(VectorTarget target) => target switch
    {
        VectorTarget.Entities => EntitySearchSql,
        VectorTarget.ScopedEntities => EntitySearchSql                                            // Chapter 20
            .Replace("embedding_space", "scoped_embedding_space", StringComparison.Ordinal)
            .Replace("embedding <=>", "scoped_embedding <=>", StringComparison.Ordinal),
        VectorTarget.CommunityReports => EntitySearchSql
            .Replace("id, name, type,", "community_id, title AS name, NULL::text AS type,", StringComparison.Ordinal)
            .Replace("FROM entities", "FROM community_reports", StringComparison.Ordinal),
        _ => EntitySearchSql
            .Replace("id, name, type,", "id, NULL::text AS name, NULL::text AS type,", StringComparison.Ordinal)
            .Replace("FROM entities", $"FROM {VectorTargets.Table(target)}", StringComparison.Ordinal),
    };

    private static string C(VectorTarget target, string name) => VectorTargets.Column(target, name);

    public async Task EnsureIndexesAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(VectorsSql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
        await conn.ReloadTypesAsync(ct);   // the vector type may be new to this pool
    }

    public async Task UpsertAsync(VectorTarget target, IReadOnlyList<VectorRecord> records, CancellationToken ct)
    {
        var table = VectorTargets.Table(target);
        var key = VectorTargets.KeyColumn(target);
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        foreach (var batch in records.Chunk(_options.BatchSize))
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            await using (var stage = new NpgsqlCommand(
                "CREATE TEMP TABLE vectors_stage (id text, embedding vector(768), embedding_space text, " +
                "embedding_input_hash text) ON COMMIT DROP", conn, tx))
                await stage.ExecuteNonQueryAsync(ct);

            await using (var copy = await conn.BeginBinaryImportAsync(
                "COPY vectors_stage (id, embedding, embedding_space, embedding_input_hash) FROM STDIN (FORMAT BINARY)", ct))
            {
                foreach (var r in batch)
                {
                    await copy.StartRowAsync(ct);
                    await copy.WriteAsync(r.Id, NpgsqlTypes.NpgsqlDbType.Text, ct);
                    await copy.WriteAsync(new Vector(r.Vector), ct);
                    await copy.WriteAsync(r.Space, NpgsqlTypes.NpgsqlDbType.Text, ct);
                    await copy.WriteAsync(r.InputHash, NpgsqlTypes.NpgsqlDbType.Text, ct);
                }
                await copy.CompleteAsync(ct);
            }

            int written;
            await using (var update = new NpgsqlCommand(
                $"UPDATE {table} t SET {C(target, "embedding")} = s.embedding, {C(target, "embedding_space")} = s.embedding_space, " +
                $"{C(target, "embedding_input_hash")} = s.embedding_input_hash FROM vectors_stage s WHERE t.{key} = s.id", conn, tx))
                written = await update.ExecuteNonQueryAsync(ct);

            if (written != batch.Length)
                throw new InvalidOperationException($"Vector batch wrote {written} of {batch.Length} rows; a {table} id is missing.");
            await tx.CommitAsync(ct);
        }
    }

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(
        VectorTarget target, float[] query, int k, EmbeddingSpace space, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var breadth = new NpgsqlCommand($"SET LOCAL hnsw.ef_search = {EfSearch}", conn, tx))
            await breadth.ExecuteNonQueryAsync(ct);   // per transaction, so it can't leak into the pool

        var hits = new List<VectorHit>();
        await using (var cmd = new NpgsqlCommand(SearchSql(target), conn, tx))
        {
            cmd.Parameters.AddWithValue("query", new Vector(query));
            cmd.Parameters.AddWithValue("space", space.ToString());
            cmd.Parameters.AddWithValue("k", k);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                hits.Add(new VectorHit(reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    VectorScores.FromPgVectorDistance(reader.GetDouble(3))));
        }
        await tx.CommitAsync(ct);
        return hits;
    }

    /// <summary>Listing 10.7: the k nearest seed entities and their relationships in one round trip.</summary>
    public async Task<IReadOnlyList<SeedRelationshipRow>> SeedsWithRelationshipsAsync(
        float[] query, int k, EmbeddingSpace space, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var breadth = new NpgsqlCommand($"SET LOCAL hnsw.ef_search = {EfSearch}", conn, tx))
            await breadth.ExecuteNonQueryAsync(ct);

        var rows = new List<SeedRelationshipRow>();
        await using (var cmd = new NpgsqlCommand(SeedsWithRelationshipsSql, conn, tx))
        {
            cmd.Parameters.AddWithValue("query", new Vector(query));
            cmd.Parameters.AddWithValue("space", space.ToString());
            cmd.Parameters.AddWithValue("k", k);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add(new SeedRelationshipRow(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    VectorScores.FromPgVectorDistance(reader.GetDouble(3)),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        await tx.CommitAsync(ct);
        return rows;
    }

    public async Task<IReadOnlyList<string>> GetSpacesAsync(VectorTarget target, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            $"SELECT DISTINCT {C(target, "embedding_space")} FROM {VectorTargets.Table(target)} WHERE {C(target, "embedding_space")} IS NOT NULL ORDER BY 1");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var spaces = new List<string>();
        while (await reader.ReadAsync(ct)) spaces.Add(reader.GetString(0));
        return spaces;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetInputHashesAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            $"SELECT {VectorTargets.KeyColumn(target)}, {C(target, "embedding_input_hash")} FROM {VectorTargets.Table(target)} WHERE {C(target, "embedding_space")} = @space");
        cmd.Parameters.AddWithValue("space", space.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct)) hashes[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
        return hashes;
    }

    public async Task<IReadOnlyList<StoredVector>> ReadVectorsAsync(VectorTarget target, EmbeddingSpace space, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            $"SELECT {VectorTargets.KeyColumn(target)}, {C(target, "embedding")} FROM {VectorTargets.Table(target)} WHERE {C(target, "embedding_space")} = @space ORDER BY 1");
        cmd.Parameters.AddWithValue("space", space.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var vectors = new List<StoredVector>();
        while (await reader.ReadAsync(ct))
            vectors.Add(new StoredVector(reader.GetString(0), reader.GetFieldValue<Vector>(1).ToArray()));
        return vectors;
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
