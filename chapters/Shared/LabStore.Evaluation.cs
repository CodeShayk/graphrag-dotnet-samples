using Neo4j.Driver;

namespace Contoso.Atlas.Labs;

/// <summary>Chapter 18's read: how many text units the current index holds per document, to resolve expected evidence.</summary>
public partial class LabStore
{
    public const string UnitsPerDocumentCypher = """
        MATCH (d:Document)-[:HAS_CHUNK]->(u:TextUnit)
        RETURN d.id AS documentId, count(u) AS units
        """;

    public const string UnitsPerDocumentSql = """
        SELECT document_id, count(*) FROM text_units GROUP BY document_id;
        """;

    public async Task<IReadOnlyDictionary<string, int>> ReadUnitsPerDocumentAsync(CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (IsNeo4j)
        {
            var result = await Driver.ExecutableQuery(UnitsPerDocumentCypher).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            foreach (var r in result.Result) counts[r["documentId"].As<string>()] = r["units"].As<int>();
        }
        else
        {
            await using var cmd = DataSource.CreateCommand(UnitsPerDocumentSql);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) counts[reader.GetString(0)] = (int)reader.GetInt64(1);
        }
        return counts;
    }
}
