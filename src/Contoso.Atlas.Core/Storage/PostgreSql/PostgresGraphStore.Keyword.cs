using Contoso.Atlas.Core.Search.Hybrid;

namespace Contoso.Atlas.Core.Storage.PostgreSql;

/// <summary>
/// Chapter 17's keyword leg on PostgreSQL (Listing 17.3): the stored tsvector, queried with websearch_to_tsquery.
/// ts_rank_cd isn't BM25 and uses no corpus statistics, so units that name an identifier sort first.
/// </summary>
public sealed partial class PostgresGraphStore
{
    /// <summary>Listing 17.3's query: @query from KeywordQuery.ForWebSearch, @identifiers from IdentifiersForWebSearch.</summary>
    public const string KeywordSearchSql = """
        SELECT t.id,
               t.search @@ idq                   AS names_identifier,
               ts_rank_cd(t.search, q)           AS rank
        FROM text_units AS t,
             websearch_to_tsquery('english', @query)       AS q,
             websearch_to_tsquery('english', @identifiers) AS idq
        WHERE t.search @@ q
          AND t.acl_group = ANY(@scopes)
        ORDER BY names_identifier DESC, rank DESC, t.id
        LIMIT @limit;
        """;

    public async Task<IReadOnlyList<KeywordHit>> SearchTextUnitsAsync(string question, IReadOnlyCollection<string> scopes,
        int limit, CancellationToken cancellationToken)
    {
        var query = KeywordQuery.ForWebSearch(question);
        if (query.Length == 0 || scopes.Count == 0 || limit <= 0) return [];
        await using var cmd = dataSource.CreateCommand(KeywordSearchSql);
        cmd.Parameters.AddWithValue("query", query);
        cmd.Parameters.AddWithValue("identifiers", KeywordQuery.IdentifiersForWebSearch(question));
        cmd.Parameters.AddWithValue("scopes", scopes.ToArray());
        cmd.Parameters.AddWithValue("limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var hits = new List<KeywordHit>();
        while (await reader.ReadAsync(cancellationToken))
            hits.Add(new KeywordHit(reader.GetString(0), reader.GetFloat(2)));
        return hits;
    }
}
