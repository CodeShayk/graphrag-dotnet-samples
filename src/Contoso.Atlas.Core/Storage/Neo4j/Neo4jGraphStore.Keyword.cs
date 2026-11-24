using Contoso.Atlas.Core.Search.Hybrid;
using Neo4j.Driver;

namespace Contoso.Atlas.Core.Storage.Neo4j;

/// <summary>Chapter 17's keyword leg on Neo4j 5.26 LTS: a Lucene full-text index over text units (Listing 17.1).</summary>
public sealed partial class Neo4jGraphStore
{
    /// <summary>Listing 17.1's schema step; <see cref="EnsureSchemaAsync"/> runs it with the constraints from Listing 9.4.</summary>
    public const string FullTextIndexCypher = """
        CREATE FULLTEXT INDEX text_unit_text IF NOT EXISTS
        FOR (t:TextUnit) ON EACH [t.text]
        """;

    /// <summary>Listing 17.1's keyword leg: $query comes from KeywordQuery.ForLucene, never from a model.</summary>
    public const string KeywordSearchCypher = """
        CALL db.index.fulltext.queryNodes('text_unit_text', $query)
        YIELD node, score
        WHERE node.aclGroup IN $scopes
        RETURN node.id AS id, score
        ORDER BY score DESC
        LIMIT $limit
        """;

    public async Task<IReadOnlyList<KeywordHit>> SearchTextUnitsAsync(string question, IReadOnlyCollection<string> scopes,
        int limit, CancellationToken cancellationToken)
    {
        var query = KeywordQuery.ForLucene(question);
        if (query.Length == 0 || scopes.Count == 0 || limit <= 0) return [];
        var result = await driver.ExecutableQuery(KeywordSearchCypher)
            .WithParameters(new { query, scopes = scopes.ToArray(), limit })
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(cancellationToken);
        return [.. result.Result.Select(r => new KeywordHit(r["id"].As<string>(), r["score"].As<double>()))];
    }
}
