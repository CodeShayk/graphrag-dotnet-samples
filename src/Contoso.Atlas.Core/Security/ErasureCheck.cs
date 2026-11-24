using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;
using NpgsqlTypes;

namespace Contoso.Atlas.Core.Security;

/// <summary>One copy kind and how many rows still point at the erased document or its text units (every n should be 0).</summary>
public sealed record ResidualCount(string Copy, long N);

/// <summary>One line of the erasure log: a deleted DOC- id and its text-unit ids, replayed after any restore.</summary>
public sealed record ErasureLogEntry(string DocumentId, IReadOnlyList<string> TextUnitIds, DateTimeOffset Erased, string RunId);

public interface IErasureCheck
{
    Task<IReadOnlyList<ResidualCount>> CountAsync(string documentId, IReadOnlyList<string> unitIds, CancellationToken ct);
}

/// <summary>Listing 20.3: residual references after an erasure, Neo4j.</summary>
public sealed class Neo4jErasureCheck(IDriver driver, IOptions<StorageOptions> options) : IErasureCheck
{
    public const string Cypher = """
        // $documentId and $unitIds come from the erasure log; every n should be 0
        MATCH (d:Document {id: $documentId})
        RETURN 'document' AS copy, count(d) AS n
        UNION ALL
        MATCH (u:TextUnit) WHERE u.id IN $unitIds
        RETURN 'text unit' AS copy, count(u) AS n
        UNION ALL
        MATCH ()-[r:RELATED]->() WHERE any(id IN r.textUnitIds WHERE id IN $unitIds)
        RETURN 'relationship provenance' AS copy, count(r) AS n
        UNION ALL
        MATCH (c:CommunityReport) WHERE any(id IN $unitIds WHERE c.findings CONTAINS id)
        RETURN 'report citation' AS copy, count(c) AS n
        """;

    public async Task<IReadOnlyList<ResidualCount>> CountAsync(string documentId, IReadOnlyList<string> unitIds, CancellationToken ct)
    {
        var result = await driver.ExecutableQuery(Cypher)
            .WithParameters(new { documentId, unitIds = unitIds.ToArray() })
            .WithConfig(new QueryConfig(database: options.Value.Neo4j.Database))
            .ExecuteAsync(ct);
        return [.. result.Result.Select(r => new ResidualCount(r["copy"].As<string>(), r["n"].As<long>()))];
    }
}

/// <summary>Listing 20.4: residual references after an erasure, PostgreSQL.</summary>
public sealed class PostgresErasureCheck(NpgsqlDataSource dataSource) : IErasureCheck
{
    public const string Sql = """
        -- @document_id and @unit_ids come from the erasure log; every n should be 0
        SELECT 'document' AS copy, count(*) AS n FROM documents WHERE id = @document_id
        UNION ALL
        SELECT 'text unit', count(*) FROM text_units WHERE id = ANY(@unit_ids)
        UNION ALL
        SELECT 'mention', count(*) FROM mentions WHERE text_unit_id = ANY(@unit_ids)
        UNION ALL
        SELECT 'relationship provenance', count(*) FROM relationships
         WHERE text_unit_ids && @unit_ids
        UNION ALL
        SELECT 'report citation', count(*) FROM community_reports r
         WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(r.findings) AS f
                       WHERE f -> 'textUnitIds' ?| @unit_ids);
        """;

    public async Task<IReadOnlyList<ResidualCount>> CountAsync(string documentId, IReadOnlyList<string> unitIds, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(Sql);
        cmd.Parameters.AddWithValue("document_id", documentId);
        cmd.Parameters.Add(new NpgsqlParameter("unit_ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = unitIds.ToArray() });
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var counts = new List<ResidualCount>();
        while (await reader.ReadAsync(ct)) counts.Add(new ResidualCount(reader.GetString(0), reader.GetInt64(1)));
        return counts;
    }
}
