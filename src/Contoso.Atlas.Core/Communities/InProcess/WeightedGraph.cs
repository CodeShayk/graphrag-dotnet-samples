namespace Contoso.Atlas.Core.Communities.InProcess;

/// <summary>One undirected, summed edge between two entities.</summary>
public sealed record WeightedEdge(string A, string B, double Weight);

/// <summary>
/// An undirected weighted graph in compact arrays: node ids sorted with <see cref="StringComparer.Ordinal"/> and mapped
/// to integers, and each node's neighbours and weights sorted by neighbour index. Every undirected edge appears in
/// both endpoints' lists. Aggregate graphs carry a node's internal weight as one self-loop entry counted both ways,
/// so that <see cref="Degree"/> (the weighted degree kᵢ) is preserved by aggregation.
/// </summary>
public sealed class WeightedGraph
{
    private readonly int[] _offsets;
    private readonly int[] _neighbours;
    private readonly double[] _weights;
    private readonly double[] _degrees;

    private WeightedGraph(IReadOnlyList<string> ids, int[] offsets, int[] neighbours, double[] weights)
    {
        Ids = ids;
        _offsets = offsets;
        _neighbours = neighbours;
        _weights = weights;
        _degrees = new double[NodeCount];
        for (int i = 0; i < NodeCount; i++)
            for (int p = offsets[i]; p < offsets[i + 1]; p++)
                _degrees[i] += weights[p];
        TwoM = _degrees.Sum();
    }

    /// <summary>The entity id of each node (index order). Aggregate graphs number their nodes instead.</summary>
    public IReadOnlyList<string> Ids { get; }

    public int NodeCount => _offsets.Length - 1;

    /// <summary>2m: the sum of all weighted degrees.</summary>
    public double TwoM { get; }

    /// <summary>Undirected edges between distinct nodes.</summary>
    public int EdgeCount => Enumerable.Range(0, NodeCount).Sum(i => Neighbours(i).Count(n => n.Neighbour > i));

    /// <summary>The weighted degree kᵢ: the sum of i's edge weights.</summary>
    public double Degree(int i) => _degrees[i];

    /// <summary>i's neighbours in ascending index order, with the summed weight of each edge.</summary>
    public IEnumerable<(int Neighbour, double Weight)> Neighbours(int i)
    {
        for (int p = _offsets[i]; p < _offsets[i + 1]; p++)
            yield return (_neighbours[p], _weights[p]);
    }

    /// <summary>Builds the graph from edges: self-loops and non-positive weights are dropped, parallel edges summed.</summary>
    public static WeightedGraph FromEdges(IEnumerable<WeightedEdge> edges)
    {
        var kept = edges.Where(e => e.A != e.B && e.Weight > 0).ToList();
        var ids = kept.SelectMany(e => new[] { e.A, e.B }).Distinct().Order(StringComparer.Ordinal).ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < ids.Count; i++) index[ids[i]] = i;

        var adjacency = NewAdjacency(ids.Count);
        foreach (var e in kept)
        {
            int a = index[e.A], b = index[e.B];
            Add(adjacency, a, b, e.Weight);
            Add(adjacency, b, a, e.Weight);
        }
        return FromAdjacency(ids, adjacency);
    }

    /// <summary>The subgraph induced by <paramref name="ids"/>; ids without an edge inside it are left out.</summary>
    public WeightedGraph Induced(IEnumerable<string> ids)
    {
        var keep = ids.ToHashSet(StringComparer.Ordinal);
        var edges = new List<WeightedEdge>();
        for (int i = 0; i < NodeCount; i++)
        {
            if (!keep.Contains(Ids[i])) continue;
            foreach (var (j, w) in Neighbours(i))
                if (j > i && keep.Contains(Ids[j])) edges.Add(new WeightedEdge(Ids[i], Ids[j], w));
        }
        return FromEdges(edges);
    }

    internal static SortedDictionary<int, double>[] NewAdjacency(int nodeCount)
    {
        var adjacency = new SortedDictionary<int, double>[nodeCount];
        for (int i = 0; i < nodeCount; i++) adjacency[i] = [];
        return adjacency;
    }

    internal static void Add(SortedDictionary<int, double>[] adjacency, int from, int to, double weight) =>
        adjacency[from][to] = adjacency[from].GetValueOrDefault(to) + weight;

    internal static WeightedGraph FromAdjacency(IReadOnlyList<string>? ids, SortedDictionary<int, double>[] adjacency)
    {
        var offsets = new int[adjacency.Length + 1];
        for (int i = 0; i < adjacency.Length; i++) offsets[i + 1] = offsets[i] + adjacency[i].Count;
        var neighbours = new int[offsets[^1]];
        var weights = new double[offsets[^1]];
        for (int i = 0, p = 0; i < adjacency.Length; i++)
            foreach (var (j, w) in adjacency[i])            // SortedDictionary: ascending neighbour index
            {
                neighbours[p] = j;
                weights[p++] = w;
            }
        return new WeightedGraph(
            ids ?? [.. Enumerable.Range(0, adjacency.Length).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            offsets, neighbours, weights);
    }
}
