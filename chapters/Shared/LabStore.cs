using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Labs;

/// <summary>
/// Read-only lab diagnostics on either store that IGraphStore doesn't offer (Chapters 11 and 12): the stored
/// community hierarchy. Every query is fixed text with parameters.
/// </summary>
public partial class LabStore(IServiceProvider services)
{
    protected StorageOptions Options { get; } = services.GetRequiredService<IOptions<StorageOptions>>().Value;

    protected bool IsNeo4j => Options.Provider == "Neo4j";

    protected IDriver Driver => services.GetRequiredService<IDriver>();

    protected NpgsqlDataSource DataSource => services.GetRequiredService<NpgsqlDataSource>();

    protected QueryConfig Neo4jConfig => new(database: Options.Neo4j.Database);

    public const string CommunitiesCypher = """
        MATCH (c:Community)
        OPTIONAL MATCH (e:Entity)-[:IN_COMMUNITY]->(c)
        OPTIONAL MATCH (p:Community)-[:PARENT_OF]->(c)
        RETURN c.id AS id, c.level AS level, p.id AS parentId, collect(DISTINCT e.id) AS entityIds
        """;

    public const string CommunitiesSql = """
        SELECT c.id, c.level, c.parent_id,
               coalesce(array_agg(m.entity_id ORDER BY m.entity_id) FILTER (WHERE m.entity_id IS NOT NULL), '{}') AS entity_ids
        FROM communities c
        LEFT JOIN community_members m ON m.community_id = c.id
        GROUP BY c.id, c.level, c.parent_id;
        """;

    /// <summary>The stored hierarchy, in natural id order, members sorted ordinally.</summary>
    public async Task<IReadOnlyList<GraphCommunity>> ReadCommunitiesAsync(CancellationToken ct)
    {
        var communities = new List<GraphCommunity>();
        if (IsNeo4j)
        {
            var result = await Driver.ExecutableQuery(CommunitiesCypher).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            communities.AddRange(result.Result.Select(r => new GraphCommunity(
                r["id"].As<string>(), r["level"].As<int>(), r["parentId"] as string,
                [.. r["entityIds"].As<List<string>>().Order(StringComparer.Ordinal)])));
        }
        else
        {
            await using var cmd = DataSource.CreateCommand(CommunitiesSql);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                communities.Add(new GraphCommunity(reader.GetString(0), reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetFieldValue<string[]>(3)));
        }
        return [.. communities.OrderBy(c => c.Id, CommunityIds.NaturalOrder)];
    }

    /// <summary>Entities by id with their Chapter 8 degree, through the store's own lookup (a zero-hop neighbourhood).</summary>
    public async Task<IReadOnlyDictionary<string, GraphEntity>> ReadEntitiesAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var neighbourhood = await services.GetRequiredService<IGraphStore>().GetNeighbourhoodAsync(
            new NeighbourhoodQuery([.. ids.Distinct()], 0, new HashSet<string>(), 0), ct);
        return neighbourhood.Entities.ToDictionary(e => e.Id, StringComparer.Ordinal);
    }
}
