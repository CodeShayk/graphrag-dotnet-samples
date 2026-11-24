namespace Contoso.Atlas.Core.Communities.InProcess;

/// <summary>
/// Leiden (Traag, Waltman and van Eck, 2019) for modularity with a resolution parameter γ, single-threaded and
/// repeatable: the only randomness is the caller's seeded <see cref="Random"/>, candidate communities are visited in
/// the order the sorted adjacency first meets them, ties leave a node where it is, and the result is labelled in the
/// order of each community's smallest member.
/// </summary>
public static class LeidenAlgorithm
{
    public static int[] Run(WeightedGraph graph, LeidenSettings s, CancellationToken ct)
    {
        var rng = new Random(s.Seed);
        int[] toAggregate = Enumerable.Range(0, graph.NodeCount).ToArray();
        WeightedGraph g = graph;
        int[] partition = Enumerable.Range(0, g.NodeCount).ToArray();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            MoveNodesFast(g, partition, Totals(g, partition), s.Resolution, rng); // phase 1
            if (CountDistinct(partition) == g.NodeCount) break;
            int[] refined = Refine(g, partition, s.Resolution, s.Theta, rng);     // phase 2
            (g, int[] map) = Aggregate(g, refined);                               // phase 3
            partition = LiftPartition(map, partition, g.NodeCount);
            ComposeInPlace(toAggregate, map);
        }
        return Renumber(toAggregate.Select(a => partition[a]).ToArray());
    }

    // ---------------------------------------------------------------- phase 1 (Listing 11.4)

    private static void MoveNodesFast(
        WeightedGraph g, int[] community, double[] total, double resolution, Random rng)
    {
        var queue = new Queue<int>(Shuffled(g.NodeCount, rng));
        var queued = new bool[g.NodeCount]; Array.Fill(queued, true);
        var weightTo = new double[g.NodeCount];                    // indexed by community id
        var touched = new List<int>();
        var empty = new Stack<int>(Enumerable.Range(0, g.NodeCount)
            .Reverse().Where(c => total[c] == 0));                 // lowest free id on top

        while (queue.TryDequeue(out int i))
        {
            queued[i] = false;
            int current = community[i];
            touched.Clear();
            foreach (var (j, w) in g.Neighbours(i))                 // sorted by j
            {
                if (j == i) continue;                               // aggregate self-loop
                if (weightTo[community[j]] == 0) touched.Add(community[j]);
                weightTo[community[j]] += w;
            }
            total[current] -= g.Degree(i);                          // take i out first
            int best = current;
            double bestGain = weightTo[current] - resolution * g.Degree(i) * total[current] / g.TwoM;
            // An empty community gains 0.
            if (bestGain < 0 && empty.TryPeek(out int e)) { best = e; bestGain = 0; }
            foreach (int c in touched)                              // first-seen order; ties stay put
            {
                double gain = weightTo[c] - resolution * g.Degree(i) * total[c] / g.TwoM;
                if (gain > bestGain) { best = c; bestGain = gain; }
            }
            total[best] += g.Degree(i);
            foreach (int c in touched) weightTo[c] = 0;
            if (best == current) continue;
            if (empty.TryPeek(out int top) && top == best) empty.Pop();
            if (total[current] == 0) empty.Push(current);

            community[i] = best;
            foreach (var (j, _) in g.Neighbours(i))
                if (!queued[j] && community[j] != best) { queue.Enqueue(j); queued[j] = true; }
        }
    }

    // ---------------------------------------------------------------- phase 2: refinement

    /// <summary>
    /// Refines each community of <paramref name="partition"/>: starting from singletons, visits nodes in seeded random
    /// order and merges a node that is still a singleton, and well connected to its community, into a well-connected
    /// sub-community of the same community. Among the merges that don't lower modularity (staying alone gains 0) it
    /// picks one with probability proportional to exp(ΔQ / θ), ΔQ being the modularity gain. Returns the refined
    /// labels; when no merge happened at all, returns the partition itself so aggregation still shrinks the graph.
    /// </summary>
    internal static int[] Refine(WeightedGraph g, int[] partition, double resolution, double theta, Random rng)
    {
        int n = g.NodeCount;
        double m = g.TwoM / 2;
        var refined = Enumerable.Range(0, n).ToArray();
        var size = new int[n]; Array.Fill(size, 1);
        var total = new double[n];                                 // K_r: weighted degree of refined community r
        var communityTotal = new double[n];                        // K_C for each moving-phase community
        var toOwn = new double[n];                                 // w(v, C − v)
        for (int v = 0; v < n; v++)
        {
            total[v] = g.Degree(v);
            communityTotal[partition[v]] += g.Degree(v);
            foreach (var (j, w) in g.Neighbours(v))
                if (j != v && partition[j] == partition[v]) toOwn[v] += w;
        }
        var external = (double[])toOwn.Clone();                    // w(r, C − r) for each refined community r

        var weightTo = new double[n];
        var touched = new List<int>();
        var candidates = new List<(int Community, double Gain)>();
        bool merged = false;

        foreach (int v in Shuffled(n, rng))
        {
            int own = refined[v];
            if (size[own] != 1) continue;                          // only singletons move
            int c = partition[v];
            double kv = g.Degree(v);
            if (toOwn[v] < resolution * kv * (communityTotal[c] - kv) / g.TwoM) continue;   // v not well connected

            touched.Clear();
            foreach (var (j, w) in g.Neighbours(v))
            {
                if (j == v || partition[j] != c) continue;
                int r = refined[j];
                if (weightTo[r] == 0) touched.Add(r);
                weightTo[r] += w;
            }

            total[own] -= kv;                                      // v leaves its singleton
            candidates.Clear();
            candidates.Add((own, 0));                              // staying alone gains 0
            foreach (int r in touched)
            {
                bool wellConnected = external[r] >= resolution * total[r] * (communityTotal[c] - total[r]) / g.TwoM;
                double gain = weightTo[r] - resolution * kv * total[r] / g.TwoM;
                if (wellConnected && gain >= 0) candidates.Add((r, gain));
            }

            int chosen = own;
            if (candidates.Count > 1)
            {
                double best = candidates.Max(x => x.Gain) / m;
                double sum = 0;
                var weights = new double[candidates.Count];
                for (int k = 0; k < candidates.Count; k++)
                    sum += weights[k] = Math.Exp((candidates[k].Gain / m - best) / theta);
                double pick = rng.NextDouble() * sum;
                for (int k = 0; k < candidates.Count; k++)
                {
                    pick -= weights[k];
                    if (pick <= 0 || k == candidates.Count - 1) { chosen = candidates[k].Community; break; }
                }
            }

            total[chosen] += kv;
            if (chosen != own)
            {
                size[own] = 0;
                size[chosen]++;
                refined[v] = chosen;
                external[chosen] += toOwn[v] - 2 * weightTo[chosen];
                merged = true;
            }
            foreach (int r in touched) weightTo[r] = 0;
        }
        return merged ? refined : (int[])partition.Clone();
    }

    // ---------------------------------------------------------------- phase 3: aggregation

    /// <summary>
    /// One node per refined community (numbered by smallest member), edge weights summed between them; weight inside a
    /// refined community becomes a self-loop counted both ways, so weighted degrees and 2m are preserved.
    /// </summary>
    internal static (WeightedGraph Graph, int[] Map) Aggregate(WeightedGraph g, int[] refined)
    {
        int[] map = Renumber(refined);
        int count = map.Length == 0 ? 0 : map.Max() + 1;
        var adjacency = WeightedGraph.NewAdjacency(count);
        for (int i = 0; i < g.NodeCount; i++)
            foreach (var (j, w) in g.Neighbours(i))
                WeightedGraph.Add(adjacency, map[i], map[j], w);
        return (WeightedGraph.FromAdjacency(null, adjacency), map);
    }

    /// <summary>Each aggregate node starts in the community its members had after the moving phase.</summary>
    internal static int[] LiftPartition(int[] map, int[] partition, int aggregateCount)
    {
        var lifted = new int[aggregateCount];
        for (int i = 0; i < map.Length; i++) lifted[map[i]] = partition[i];
        return Renumber(lifted);
    }

    /// <summary>Follows one more aggregation: original node o now sits in aggregate node map[toAggregate[o]].</summary>
    internal static void ComposeInPlace(int[] toAggregate, int[] map)
    {
        for (int o = 0; o < toAggregate.Length; o++) toAggregate[o] = map[toAggregate[o]];
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Labels 0, 1, 2… in the order of each label's smallest member, so a partition always reads the same.</summary>
    internal static int[] Renumber(int[] labels)
    {
        var next = new Dictionary<int, int>();
        var result = new int[labels.Length];
        for (int i = 0; i < labels.Length; i++)
        {
            if (!next.TryGetValue(labels[i], out int label)) next[labels[i]] = label = next.Count;
            result[i] = label;
        }
        return result;
    }

    /// <summary>A seeded Fisher–Yates shuffle of 0 … n − 1.</summary>
    internal static int[] Shuffled(int n, Random rng)
    {
        var order = Enumerable.Range(0, n).ToArray();
        for (int i = n - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
        return order;
    }

    internal static double[] Totals(WeightedGraph g, int[] partition)
    {
        var total = new double[g.NodeCount];
        for (int i = 0; i < g.NodeCount; i++) total[partition[i]] += g.Degree(i);
        return total;
    }

    internal static int CountDistinct(int[] partition) => partition.Distinct().Count();
}
