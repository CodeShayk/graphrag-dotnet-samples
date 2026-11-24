using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Local;
using Neo4j.Driver;

namespace Contoso.Atlas.Core.Storage.Neo4j;

/// <summary>Chapter 14's reads: one capped hop, text units, mentions, and the community tree with its reports.</summary>
public sealed partial class Neo4jGraphStore
{
    // ---------------------------------------------------------------- Listing 14.2

    public const string NeighbourhoodHopCypher = """
        UNWIND $frontier AS fromId
        MATCH (f:Entity {id: fromId})-[r:RELATED]-(n:Entity)
        WITH fromId, r, n ORDER BY CASE WHEN fromId STARTS WITH 'service:' AND r.kind IN $pinnedKinds THEN 0 ELSE 1 END, r.weight DESC, n.id
        WITH fromId, collect({r: r, n: n})[0..$fetchPerEntity] AS kept
        UNWIND kept AS k
        RETURN fromId, startNode(k.r).id AS sourceId, endNode(k.r).id AS targetId,
               k.r.kind AS kind, k.r.description AS description, k.r.weight AS weight,
               k.r.textUnitIds AS textUnitIds, k.r.validFrom AS validFrom, k.r.validTo AS validTo,
               k.n.id AS otherId, k.n.degree AS otherDegree,
               coalesce(k.r.aclGroups, []) AS aclGroups, k.r.scopedDescription AS scopedDescription,
               k.r.scopedWeight AS scopedWeight
        """;

    private const string HopMatch = "MATCH (f:Entity {id: fromId})-[r:RELATED]-(n:Entity)";

    /// <summary>The pinned-only call: Listing 14.2 with <c>WHERE r.kind IN $pinnedKinds</c> after the MATCH.</summary>
    public static string PinnedOnlyHopCypher { get; } =
        NeighbourhoodHopCypher.Replace(HopMatch, HopMatch + " WHERE r.kind IN $pinnedKinds", StringComparison.Ordinal);

    public async Task<IReadOnlyList<FetchedEdge>> GetNeighbourhoodAsync(IReadOnlyList<string> frontier,
        IReadOnlyList<string> pinnedKinds, int fetchPerEntity, bool pinnedOnly, CancellationToken cancellationToken)
    {
        if (frontier.Count == 0) return [];
        var result = await driver.ExecutableQuery(pinnedOnly ? PinnedOnlyHopCypher : NeighbourhoodHopCypher)
            .WithParameters(new { frontier = frontier.ToArray(), pinnedKinds = pinnedKinds.ToArray(), fetchPerEntity })
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync(cancellationToken);
        return [.. result.Result.Select(r => new FetchedEdge(r["fromId"].As<string>(), r["otherId"].As<string>(),
            new GraphRelationship(r["sourceId"].As<string>(), r["targetId"].As<string>(), r["kind"].As<string>(),
                r["description"].As<string>(), r["weight"].As<double>(), r["textUnitIds"].As<List<string>>(),
                ReadDate(r["validFrom"]), ReadDate(r["validTo"]))
            {
                AclGroups = Strings(r, "aclGroups"),                        // Chapter 20
                ScopedDescription = r.Keys.Contains("scopedDescription") ? r["scopedDescription"] as string : null,
                ScopedWeight = r.Keys.Contains("scopedWeight") && r["scopedWeight"] is double w ? w : null,
            }))];
    }

    /// <summary>A Neo4j DATE (or its string form) as DateOnly.</summary>
    public static DateOnly? ReadDate(object? value) => value switch
    {
        null => null,
        LocalDate d => new DateOnly(d.Year, d.Month, d.Day),
        string s => ParseDate(s),
        _ => throw new FormatException($"Unexpected date value of type {value.GetType().Name}."),
    };

    // ---------------------------------------------------------------- text units, mentions, reports

    public const string TextUnitsByIdCypher = """
        UNWIND $ids AS id
        MATCH (u:TextUnit {id: id})
        RETURN u.id AS id, u.documentId AS documentId, u.chunkIndex AS chunkIndex, u.text AS text,
               u.contentHash AS contentHash, u.tokenCount AS tokenCount, u.overlapTokens AS overlapTokens,
               u.sectionPaths AS sectionPaths, u.firstPage AS firstPage, u.lastPage AS lastPage,
               u.aclGroup AS aclGroup, u.chunkerVersion AS chunkerVersion
        """;

    public const string MentionsOfCypher = """
        UNWIND $ids AS id
        MATCH (u:TextUnit)-[:MENTIONS]->(e:Entity {id: id})
        RETURN u.id AS textUnitId, e.id AS entityId
        ORDER BY entityId, textUnitId
        """;

    public const string CommunitiesCypher = """
        MATCH (c:Community)
        OPTIONAL MATCH (e:Entity)-[:IN_COMMUNITY]->(c)
        OPTIONAL MATCH (p:Community)-[:PARENT_OF]->(c)
        RETURN c.id AS id, c.level AS level, p.id AS parentId, collect(DISTINCT e.id) AS entityIds
        """;

    // Only reports a stored community holds (retired reports have no HAS_REPORT edge).
    public const string ReportsCypher = """
        MATCH (:Community)-[:HAS_REPORT]->(r:CommunityReport)
        RETURN r.id AS communityId, r.level AS level, r.title AS title, r.summary AS summary, r.impact AS impact,
               r.impactExplanation AS impactExplanation, r.findings AS findings,
               r.sourceDocumentIds AS sourceDocumentIds, r.aclGroups AS aclGroups, r.flags AS flags,
               r.membershipHash AS membershipHash, r.promptVersion AS promptVersion, r.scopedVariant AS scopedVariant
        """;

    public async Task<IReadOnlyList<TextUnit>> GetTextUnitsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        var result = await driver.ExecutableQuery(TextUnitsByIdCypher).WithParameters(new { ids = ids.ToArray() })
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database)).ExecuteAsync(cancellationToken);
        return [.. result.Result.Select(r => new TextUnit(
            r["id"].As<string>(), r["documentId"].As<string>(), r["chunkIndex"].As<int>(), r["text"].As<string>(),
            r["contentHash"].As<string>(), r["tokenCount"].As<int>(), r["overlapTokens"].As<int>(),
            r["sectionPaths"].As<List<string>>(), r["firstPage"].As<int?>(), r["lastPage"].As<int?>(),
            r["aclGroup"].As<string>(), r["chunkerVersion"].As<string>()))];
    }

    public async Task<IReadOnlyList<MentionEdge>> GetMentionsAsync(IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken)
    {
        if (entityIds.Count == 0) return [];
        var result = await driver.ExecutableQuery(MentionsOfCypher).WithParameters(new { ids = entityIds.ToArray() })
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database)).ExecuteAsync(cancellationToken);
        return [.. result.Result.Select(r => new MentionEdge(r["textUnitId"].As<string>(), r["entityId"].As<string>()))];
    }

    public async Task<CommunityReportSet> GetCommunityReportsAsync(CancellationToken cancellationToken)
    {
        var config = new QueryConfig(database: _options.Neo4j.Database);
        var communities = await driver.ExecutableQuery(CommunitiesCypher).WithConfig(config).ExecuteAsync(cancellationToken);
        var reports = await driver.ExecutableQuery(ReportsCypher).WithConfig(config).ExecuteAsync(cancellationToken);
        return new CommunityReportSet(
            [.. communities.Result.Select(r => new GraphCommunity(r["id"].As<string>(), r["level"].As<int>(), r["parentId"] as string,
                    [.. r["entityIds"].As<List<string>>().Order(StringComparer.Ordinal)]))
                .OrderBy(c => c.Id, CommunityIds.NaturalOrder)],
            [.. reports.Result.Select(r => new CommunityReport(
                    r["communityId"].As<string>(), r["level"].As<int>(), r["title"].As<string>(), r["summary"].As<string>(),
                    r["impact"].As<double>(), r["impactExplanation"].As<string>(), FindingsJson.Deserialize(r["findings"].As<string>()),
                    r["sourceDocumentIds"].As<List<string>>(), r["aclGroups"].As<List<string>>(), r["flags"].As<List<string>>(),
                    r["membershipHash"].As<string>(), r["promptVersion"].As<string>())
                    { ScopedVariant = FindingsJson.DeserializeVariant(r["scopedVariant"] as string) })   // Chapter 20
                .OrderBy(r => r.CommunityId, CommunityIds.NaturalOrder)]);
    }
}
