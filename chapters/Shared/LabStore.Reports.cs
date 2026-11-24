using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;
using Neo4j.Driver;

namespace Contoso.Atlas.Labs;

/// <summary>Chapter 12's reads: stored reports, and which cited relationship keys and text-unit ids exist.</summary>
public partial class LabStore
{
    public const string ReportsCypher = """
        MATCH (r:CommunityReport)
        WHERE $ids IS NULL OR r.id IN $ids
        RETURN r.id AS communityId, r.level AS level, r.title AS title, r.summary AS summary, r.impact AS impact,
               r.impactExplanation AS impactExplanation, r.findings AS findings,
               r.sourceDocumentIds AS sourceDocumentIds, r.aclGroups AS aclGroups, r.flags AS flags,
               r.membershipHash AS membershipHash, r.promptVersion AS promptVersion
        """;

    public const string ReportsSql = """
        SELECT community_id, level, title, summary, impact, impact_explanation, findings::text,
               source_document_ids, acl_groups, flags, membership_hash, prompt_version
        FROM community_reports
        WHERE @all OR community_id = ANY (@ids);
        """;

    /// <summary>Stored reports, all of them when <paramref name="communityIds"/> is null.</summary>
    public async Task<IReadOnlyList<CommunityReport>> ReadReportsAsync(IReadOnlyList<string>? communityIds, CancellationToken ct)
    {
        var reports = new List<CommunityReport>();
        if (IsNeo4j)
        {
            var result = await Driver.ExecutableQuery(ReportsCypher)
                .WithParameters(new { ids = communityIds?.ToArray() }).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            reports.AddRange(result.Result.Select(r => new CommunityReport(
                r["communityId"].As<string>(), r["level"].As<int>(), r["title"].As<string>(), r["summary"].As<string>(),
                r["impact"].As<double>(), r["impactExplanation"].As<string>(), FindingsJson.Deserialize(r["findings"].As<string>()),
                r["sourceDocumentIds"].As<List<string>>(), r["aclGroups"].As<List<string>>(), r["flags"].As<List<string>>(),
                r["membershipHash"].As<string>(), r["promptVersion"].As<string>())));
        }
        else
        {
            await using var cmd = DataSource.CreateCommand(ReportsSql);
            cmd.Parameters.AddWithValue("all", communityIds is null);
            cmd.Parameters.AddWithValue("ids", communityIds?.ToArray() ?? []);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                reports.Add(new CommunityReport(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                    reader.GetDouble(4), reader.GetString(5), FindingsJson.Deserialize(reader.GetString(6)),
                    reader.GetFieldValue<string[]>(7), reader.GetFieldValue<string[]>(8), reader.GetFieldValue<string[]>(9),
                    reader.GetString(10), reader.GetString(11)));
        }
        return [.. reports.OrderBy(r => r.CommunityId, Core.Communities.CommunityIds.NaturalOrder)];
    }

    /// <summary>The subset of <paramref name="keys"/> ("source|target|kind") that names a stored relationship.</summary>
    public async Task<IReadOnlySet<string>> ExistingRelationshipKeysAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var parsed = keys.Select(RelationshipKey.Parse).ToList();
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (parsed.Count == 0) return found;
        if (IsNeo4j)
        {
            var rows = parsed.Select(k => new Dictionary<string, object?>
            {
                ["sourceId"] = k.SourceId, ["targetId"] = k.TargetId, ["kind"] = k.Kind, ["key"] = k.ToString(),
            }).ToList();
            var result = await Driver.ExecutableQuery("""
                    UNWIND $rows AS k
                    MATCH (:Entity {id: k.sourceId})-[:RELATED {kind: k.kind}]->(:Entity {id: k.targetId})
                    RETURN DISTINCT k.key AS key
                    """)
                .WithParameters(new { rows }).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            found.UnionWith(result.Result.Select(r => r["key"].As<string>()));
        }
        else
        {
            await using var cmd = DataSource.CreateCommand("""
                SELECT r.source_id || '|' || r.target_id || '|' || r.kind
                FROM relationships r
                JOIN unnest(@sources::text[], @targets::text[], @kinds::text[]) AS k(s, t, kind)
                  ON r.source_id = k.s AND r.target_id = k.t AND r.kind = k.kind;
                """);
            cmd.Parameters.AddWithValue("sources", parsed.Select(k => k.SourceId).ToArray());
            cmd.Parameters.AddWithValue("targets", parsed.Select(k => k.TargetId).ToArray());
            cmd.Parameters.AddWithValue("kinds", parsed.Select(k => k.Kind).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) found.Add(reader.GetString(0));
        }
        return found;
    }

    /// <summary>The subset of <paramref name="ids"/> that names a stored text unit.</summary>
    public async Task<IReadOnlySet<string>> ExistingTextUnitIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Count == 0) return found;
        if (IsNeo4j)
        {
            var result = await Driver.ExecutableQuery("UNWIND $ids AS id MATCH (u:TextUnit {id: id}) RETURN u.id AS id")
                .WithParameters(new { ids = ids.ToArray() }).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            found.UnionWith(result.Result.Select(r => r["id"].As<string>()));
        }
        else
        {
            await using var cmd = DataSource.CreateCommand("SELECT id FROM text_units WHERE id = ANY (@ids)");
            cmd.Parameters.AddWithValue("ids", ids.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) found.Add(reader.GetString(0));
        }
        return found;
    }
}
