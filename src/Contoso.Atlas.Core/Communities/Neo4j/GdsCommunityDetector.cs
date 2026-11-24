using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace Contoso.Atlas.Core.Communities.Neo4j;

/// <summary>
/// Leiden in Neo4j Graph Data Science: an undirected, summed Cypher-aggregation projection with the hub policy and the
/// recursion scope applied, gds.leiden.stream at concurrency 1, and a drop in finally. Every projection has a unique
/// atlas-entities-* name.
/// </summary>
public sealed class GdsCommunityDetector(IDriver driver, IOptions<StorageOptions> options) : ICommunityDetector
{
    public const string ProjectionPrefix = "atlas-entities-";

    // Listing 11.1
    public const string ProjectCypher = """
        MATCH (a:Entity)-[r:RELATED]-(b:Entity)
        WHERE a.id < b.id
          AND NOT a.id IN $excluded AND NOT b.id IN $excluded
          AND ($scope IS NULL OR (a.id IN $scope AND b.id IN $scope))
        WITH a, b, sum(r.weight) AS w
        WITH a, b, w * CASE WHEN a.id IN $downWeighted OR b.id IN $downWeighted
                            THEN $factor ELSE 1.0 END AS weight
        ORDER BY a.id, b.id
        RETURN gds.graph.project($graphName, a, b,
                 { relationshipProperties: { weight: weight } },
                 { undirectedRelationshipTypes: ['*'] }) AS g
        """;

    public const string LeidenCypher = """
        CALL gds.leiden.stream($graphName, {
          relationshipWeightProperty: 'weight',
          gamma: $resolution, theta: $theta, randomSeed: $seed,
          includeIntermediateCommunities: true, concurrency: 1 })
        YIELD nodeId, communityId, intermediateCommunityIds
        RETURN gds.util.asNode(nodeId).id AS entityId, communityId, intermediateCommunityIds
        ORDER BY entityId
        """;

    // Listing 11.2
    public async Task<IReadOnlyList<CommunityAssignment>> PartitionAsync(
        IReadOnlyList<string>? scope, LeidenSettings s, CancellationToken ct)
    {
        string graphName = $"atlas-entities-{Guid.NewGuid():N}";
        var p = new
        {
            graphName, scope, excluded = s.Hubs.Excluded, downWeighted = s.Hubs.DownWeighted,
            factor = s.Hubs.Factor, resolution = s.Resolution, theta = s.Theta, seed = s.Seed
        };
        await using IAsyncSession session =
            driver.AsyncSession(o => o.WithDatabase(options.Value.Neo4j.Database));
        try
        {
            // Auto-commit: a retried managed transaction would project the same name twice.
            await (await session.RunAsync(ProjectCypher, p)).ConsumeAsync();
            ct.ThrowIfCancellationRequested();
            IResultCursor rows = await session.RunAsync(LeidenCypher, p);
            return await rows.ToListAsync(r => new CommunityAssignment(
                r["entityId"].As<string>(), r["communityId"].As<long>(),
                r["intermediateCommunityIds"].As<List<long>>()));
        }
        finally
        {
            // No token: the projection must go even when the run is cancelled.
            await (await session.RunAsync(
                "CALL gds.graph.drop($graphName, false) YIELD graphName RETURN graphName",
                new { graphName })).ConsumeAsync();
        }
    }

    /// <summary>The GDS build behind every run; record it with the run, because another build can move entities.</summary>
    public async Task<string> GdsVersionAsync(CancellationToken ct)
    {
        var result = await driver.ExecutableQuery("RETURN gds.version() AS version")
            .WithConfig(new QueryConfig(database: options.Value.Neo4j.Database)).ExecuteAsync(ct);
        return result.Result[0]["version"].As<string>();
    }

    /// <summary>Drops projections a crashed run left behind (names starting atlas-entities-) and returns their names.</summary>
    public async Task<IReadOnlyList<string>> DropLeftoverProjectionsAsync(CancellationToken ct)
    {
        var config = new QueryConfig(database: options.Value.Neo4j.Database);
        var listed = await driver.ExecutableQuery(
                "CALL gds.graph.list() YIELD graphName WHERE graphName STARTS WITH $prefix RETURN graphName ORDER BY graphName")
            .WithParameters(new { prefix = ProjectionPrefix }).WithConfig(config).ExecuteAsync(ct);
        var names = listed.Result.Select(r => r["graphName"].As<string>()).ToList();
        foreach (var graphName in names)
            await driver.ExecutableQuery("CALL gds.graph.drop($graphName, false) YIELD graphName RETURN graphName")
                .WithParameters(new { graphName }).WithConfig(config).ExecuteAsync(ct);
        return names;
    }
}
