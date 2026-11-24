using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Local;

namespace Contoso.Atlas.Core.Storage.PostgreSql;

/// <summary>Chapter 14's reads: one capped hop per statement, text units, mentions, and the community tree with its reports.</summary>
public sealed partial class PostgresGraphStore
{
    // ---------------------------------------------------------------- Listing 14.3

    public const string NeighbourhoodHopSql = """
        WITH frontier AS (SELECT unnest(@frontier::text[]) AS from_id),
        edges AS (
          SELECT f.from_id, r.*,
                 CASE WHEN r.source_id = f.from_id THEN r.target_id ELSE r.source_id END AS other_id,
                 row_number() OVER (PARTITION BY f.from_id
                                    ORDER BY r.weight DESC, r.source_id, r.target_id) AS rn
          FROM frontier f
          JOIN relationships r ON r.source_id = f.from_id OR r.target_id = f.from_id
        )
        SELECT e.from_id, e.source_id, e.target_id, e.kind, e.description, e.weight,
               e.text_unit_ids, e.valid_from, e.valid_to, o.id AS other_id, o.degree AS other_degree,
               e.acl_groups, e.scoped_description, e.scoped_weight
        FROM edges e JOIN entities o ON o.id = e.other_id
        WHERE e.rn <= @fetch_per_entity OR (e.from_id LIKE 'service:%' AND e.kind = ANY(@pinned_kinds));
        """;

    public async Task<IReadOnlyList<FetchedEdge>> GetNeighbourhoodAsync(IReadOnlyList<string> frontier,
        IReadOnlyList<string> pinnedKinds, int fetchPerEntity, bool pinnedOnly, CancellationToken cancellationToken)
    {
        if (frontier.Count == 0) return [];
        await using var cmd = dataSource.CreateCommand(NeighbourhoodHopSql);
        cmd.Parameters.AddWithValue("frontier", frontier.ToArray());
        cmd.Parameters.AddWithValue("pinned_kinds", pinnedKinds.ToArray());
        cmd.Parameters.AddWithValue("fetch_per_entity", pinnedOnly ? 0 : fetchPerEntity);   // 0 leaves only the pinned branch
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var edges = new List<FetchedEdge>();
        while (await reader.ReadAsync(cancellationToken))
            edges.Add(new FetchedEdge(reader.GetString(0), reader.GetString(9), new GraphRelationship(
                reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDouble(5),
                reader.GetFieldValue<string[]>(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateOnly>(8))
            {
                AclGroups = reader.GetFieldValue<string[]>(11),                   // Chapter 20
                ScopedDescription = reader.IsDBNull(12) ? null : reader.GetString(12),
                ScopedWeight = reader.IsDBNull(13) ? null : reader.GetDouble(13),
            }));
        return edges;
    }

    // ---------------------------------------------------------------- text units, mentions, reports

    public const string TextUnitsByIdSql = """
        SELECT id, document_id, chunk_index, text, content_hash, token_count, overlap_tokens, section_paths,
               first_page, last_page, acl_group, chunker_version
        FROM text_units WHERE id = ANY (@ids) ORDER BY id;
        """;

    public const string MentionsOfSql = """
        SELECT text_unit_id, entity_id FROM mentions WHERE entity_id = ANY (@ids) ORDER BY entity_id, text_unit_id;
        """;

    public const string CommunitiesSql = """
        SELECT c.id, c.level, c.parent_id,
               coalesce(array_agg(m.entity_id ORDER BY m.entity_id) FILTER (WHERE m.entity_id IS NOT NULL), '{}') AS entity_ids
        FROM communities c
        LEFT JOIN community_members m ON m.community_id = c.id
        GROUP BY c.id, c.level, c.parent_id;
        """;

    // Only reports a stored community holds, the same rule as Neo4j's HAS_REPORT edge.
    public const string ReportsSql = """
        SELECT r.community_id, r.level, r.title, r.summary, r.impact, r.impact_explanation, r.findings::text,
               r.source_document_ids, r.acl_groups, r.flags, r.membership_hash, r.prompt_version, r.scoped_variant::text
        FROM community_reports r JOIN communities c ON c.id = r.community_id;
        """;

    public async Task<IReadOnlyList<TextUnit>> GetTextUnitsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        await using var cmd = dataSource.CreateCommand(TextUnitsByIdSql);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var units = new List<TextUnit>();
        while (await reader.ReadAsync(cancellationToken))
            units.Add(new TextUnit(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetFieldValue<string[]>(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.GetString(10), reader.GetString(11)));
        return units;
    }

    public async Task<IReadOnlyList<MentionEdge>> GetMentionsAsync(IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken)
    {
        if (entityIds.Count == 0) return [];
        await using var cmd = dataSource.CreateCommand(MentionsOfSql);
        cmd.Parameters.AddWithValue("ids", entityIds.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var mentions = new List<MentionEdge>();
        while (await reader.ReadAsync(cancellationToken)) mentions.Add(new MentionEdge(reader.GetString(0), reader.GetString(1)));
        return mentions;
    }

    public async Task<CommunityReportSet> GetCommunityReportsAsync(CancellationToken cancellationToken)
    {
        var communities = new List<GraphCommunity>();
        await using (var cmd = dataSource.CreateCommand(CommunitiesSql))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                communities.Add(new GraphCommunity(reader.GetString(0), reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetFieldValue<string[]>(3)));
        var reports = new List<CommunityReport>();
        await using (var cmd = dataSource.CreateCommand(ReportsSql))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                reports.Add(new CommunityReport(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                    reader.GetDouble(4), reader.GetString(5), FindingsJson.Deserialize(reader.GetString(6)),
                    reader.GetFieldValue<string[]>(7), reader.GetFieldValue<string[]>(8), reader.GetFieldValue<string[]>(9),
                    reader.GetString(10), reader.GetString(11))
                    { ScopedVariant = FindingsJson.DeserializeVariant(reader.IsDBNull(12) ? null : reader.GetString(12)) });   // Chapter 20
        return new CommunityReportSet([.. communities.OrderBy(c => c.Id, CommunityIds.NaturalOrder)],
            [.. reports.OrderBy(r => r.CommunityId, CommunityIds.NaturalOrder)]);
    }
}
