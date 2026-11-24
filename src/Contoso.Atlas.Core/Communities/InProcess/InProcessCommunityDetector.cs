using Contoso.Atlas.Core.Storage;
using Npgsql;

namespace Contoso.Atlas.Core.Communities.InProcess;

/// <summary>
/// Leiden in C# for the PostgreSQL backend. A call with scope null (the start of a hierarchy build) loads the
/// undirected, summed entity graph with load-graph.sql, which drops the excluded hubs, and applies the down-weighting
/// factor in C#; scoped calls cut induced subgraphs from that graph in memory. Entities with no edge in the scope get
/// no community from Leiden; a scoped member left without an edge comes back as a singleton so no member is lost.
/// </summary>
public sealed class InProcessCommunityDetector : ICommunityDetector
{
    private readonly Func<HubPolicy, CancellationToken, Task<IReadOnlyList<WeightedEdge>>> _loadEdges;
    private WeightedGraph? _graph;
    private HubPolicy? _loadedFor;

    public InProcessCommunityDetector(NpgsqlDataSource dataSource)
        : this((hubs, ct) => LoadAsync(dataSource, hubs, ct))
    {
    }

    /// <summary>For tests and other sources: <paramref name="loadEdges"/> returns the summed undirected edges.</summary>
    public InProcessCommunityDetector(Func<HubPolicy, CancellationToken, Task<IReadOnlyList<WeightedEdge>>> loadEdges) =>
        _loadEdges = loadEdges;

    public static string LoadGraphSql => SqlResource.Read("Communities/InProcess/load-graph.sql");

    /// <summary>The graph the last unscoped call loaded (the lab prints its node and edge counts).</summary>
    public WeightedGraph? LoadedGraph => _graph;

    public async Task<IReadOnlyList<CommunityAssignment>> PartitionAsync(
        IReadOnlyList<string>? scope, LeidenSettings settings, CancellationToken ct)
    {
        if (scope is null || _graph is null || !Equals(_loadedFor, settings.Hubs))
        {
            _graph = WeightedGraph.FromEdges(ApplyHubs(await _loadEdges(settings.Hubs, ct), settings.Hubs));
            _loadedFor = settings.Hubs;
        }

        var g = scope is null ? _graph : _graph.Induced(scope);
        var labels = LeidenAlgorithm.Run(g, settings, ct);
        var assignments = g.Ids.Select((id, i) => new CommunityAssignment(id, labels[i], [])).ToList();

        if (scope is not null)
        {
            long next = labels.Length == 0 ? 0 : labels.Max() + 1;
            var placed = g.Ids.ToHashSet(StringComparer.Ordinal);
            foreach (var id in scope.Where(id => !placed.Contains(id)).Distinct().Order(StringComparer.Ordinal))
                assignments.Add(new CommunityAssignment(id, next++, []));
        }
        return assignments;
    }

    /// <summary>Drops edges touching an excluded hub and multiplies edges touching a down-weighted hub by the factor.</summary>
    public static IReadOnlyList<WeightedEdge> ApplyHubs(IEnumerable<WeightedEdge> edges, HubPolicy hubs)
    {
        var excluded = hubs.Excluded.ToHashSet(StringComparer.Ordinal);
        var down = hubs.DownWeighted.ToHashSet(StringComparer.Ordinal);
        return [.. edges
            .Where(e => !excluded.Contains(e.A) && !excluded.Contains(e.B))
            .Select(e => down.Contains(e.A) || down.Contains(e.B) ? e with { Weight = e.Weight * hubs.Factor } : e)];
    }

    private static async Task<IReadOnlyList<WeightedEdge>> LoadAsync(NpgsqlDataSource dataSource, HubPolicy hubs, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(LoadGraphSql);
        cmd.Parameters.AddWithValue("excluded", hubs.Excluded.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var edges = new List<WeightedEdge>();
        while (await reader.ReadAsync(ct))
            edges.Add(new WeightedEdge(reader.GetString(0), reader.GetString(1), reader.GetDouble(2)));
        return edges;
    }
}
