using System.Diagnostics;
using System.Text.Json;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Communities.InProcess;
using Contoso.Atlas.Core.Communities.Neo4j;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace Contoso.Atlas.Labs.Chapter11;

/// <summary>A clustering run as the cluster command writes it and the diff command reads it.</summary>
public sealed record ClusterRun(string Setup, LeidenSettings Settings, IReadOnlyList<GraphCommunity> Communities);

/// <summary>Per-level summaries: community count and sizes, largest first.</summary>
public static class HierarchySummary
{
    public static IReadOnlyList<(int Level, int Communities, IReadOnlyList<int> Sizes)> PerLevel(IReadOnlyList<GraphCommunity> communities) =>
        [.. communities.GroupBy(c => c.Level).OrderBy(g => g.Key)
            .Select(g => (g.Key, g.Count(), (IReadOnlyList<int>)[.. g.Select(c => c.EntityIds.Count).OrderDescending()]))];

    /// <summary>One line per community at a level: id, size and the top members by Chapter 8's degree (ties by id).</summary>
    public static IReadOnlyList<string> Inspect(IReadOnlyList<GraphCommunity> communities, int level, int top,
        IReadOnlyDictionary<string, int> degree)
    {
        var atLevel = communities.Where(c => c.Level == level).OrderBy(c => c.Id, CommunityIds.NaturalOrder).ToList();
        var lines = new List<string> { $"level {level} · {atLevel.Count} communities (top {top} by degree)" };
        foreach (var c in atLevel)
        {
            var members = c.EntityIds.OrderByDescending(id => degree.GetValueOrDefault(id))
                .ThenBy(id => id, StringComparer.Ordinal).Take(top);
            lines.Add($"{c.Id,-3} {c.EntityIds.Count,2}  {string.Join(", ", members)}");
        }
        return lines;
    }
}

/// <summary>The cluster, diff and inspect commands.</summary>
public static class ClusterLab
{
    public const string ProjectedCountsCypher = """
        MATCH (a:Entity)-[:RELATED]-(b:Entity)
        WHERE a.id < b.id AND NOT a.id IN $excluded AND NOT b.id IN $excluded
        WITH DISTINCT a, b
        WITH collect(a.id) + collect(b.id) AS ends, count(*) AS edges
        UNWIND ends AS id
        RETURN count(DISTINCT id) AS nodes, edges
        """;

    // ---------------------------------------------------------------- cluster

    public static async Task<int> ClusterAsync(IServiceProvider services, int seed, string output, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptions<ClusteringOptions>>().Value;
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var settings = options.ToSettings(seed);
        var store = services.GetRequiredService<IGraphStore>();
        var detector = services.GetRequiredService<ICommunityDetector>();

        await store.EnsureSchemaAsync(ct);
        string engine;
        if (detector is GdsCommunityDetector gds)
        {
            var leftovers = await gds.DropLeftoverProjectionsAsync(ct);
            if (leftovers.Count > 0)
                Console.WriteLine($"Dropped {leftovers.Count} leftover projection(s): {string.Join(", ", leftovers)}");
            engine = $"GDS {await gds.GdsVersionAsync(ct)}, concurrency 1";
        }
        else
        {
            engine = $"in-process Leiden on .NET {Environment.Version}, single thread";
        }

        var clock = Stopwatch.StartNew();
        var hierarchy = await services.GetRequiredService<HierarchyBuilder>().BuildAsync(settings, ct);
        var elapsed = clock.Elapsed;
        var (nodes, edges) = await ProjectedCountsAsync(services, detector, settings, ct);
        await store.ReplaceCommunitiesAsync(hierarchy, ct);

        var setup = $"{Environment.MachineName} · {storage.Provider} · {engine} · projected {nodes} nodes, {edges} edges · " +
                    $"γ {settings.Resolution} · θ {settings.Theta} · seed {settings.Seed} · max size {settings.MaxClusterSize} · " +
                    $"hubs {settings.Hubs.Excluded.Count} excluded, {settings.Hubs.DownWeighted.Count} down-weighted ×{settings.Hubs.Factor} · " +
                    $"atlas-corpus-v1.0 · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);

        var levels = HierarchySummary.PerLevel(hierarchy);
        Console.WriteLine($"{levels.Count} level(s), built in {elapsed.TotalSeconds:F2} s, written with ReplaceCommunitiesAsync");
        foreach (var (level, count, sizes) in levels)
        {
            int oversized = sizes.Count(s => s > settings.MaxClusterSize);
            Console.WriteLine($"  level {level}: {count} communities, sizes {string.Join(" ", sizes)}" +
                              (oversized > 0 ? $" ({oversized} over {settings.MaxClusterSize})" : ""));
        }
        if (levels.Count < 2)
            Console.WriteLine($"  No root community holds more than {settings.MaxClusterSize} entities, so there is no level 1.");

        var path = LabPaths.ResolveCapture(output);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new ClusterRun(setup, settings, hierarchy), LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
        return 0;
    }

    private static async Task<(long Nodes, long Edges)> ProjectedCountsAsync(
        IServiceProvider services, ICommunityDetector detector, LeidenSettings settings, CancellationToken ct)
    {
        if (detector is InProcessCommunityDetector inProcess && inProcess.LoadedGraph is { } graph)
            return (graph.NodeCount, graph.EdgeCount);

        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var result = await services.GetRequiredService<IDriver>().ExecutableQuery(ProjectedCountsCypher)
            .WithParameters(new { excluded = settings.Hubs.Excluded.ToArray() })
            .WithConfig(new QueryConfig(database: storage.Neo4j.Database)).ExecuteAsync(ct);
        return result.Result.Count == 0 ? (0, 0) : (result.Result[0]["nodes"].As<long>(), result.Result[0]["edges"].As<long>());
    }

    // ---------------------------------------------------------------- diff

    public static async Task<IReadOnlyList<GraphCommunity>> ReadRunAsync(string path, CancellationToken ct)
    {
        var full = LabPaths.ResolveCapture(path);
        if (!File.Exists(full)) throw new LabUsageException($"'{full}' doesn't exist. Write it with `cluster --seed N --out {path}`.");
        var run = JsonSerializer.Deserialize<ClusterRun>(await File.ReadAllTextAsync(full, ct), LabCorpus.Json)
                  ?? throw new LabUsageException($"'{full}' is not a cluster run.");
        return run.Communities;
    }

    public static async Task<int> DiffAsync(IReadOnlyList<string> files, CancellationToken ct)
    {
        if (files.Count != 2) throw new LabUsageException("diff needs two run files: diff captures/run-a.json captures/run-b.json");
        var a = await ReadRunAsync(files[0], ct);
        var b = await ReadRunAsync(files[1], ct);
        Console.WriteLine($"Weighted best-match Jaccard, level by level: A = {files[0]}, B = {files[1]}");
        foreach (var l in MembershipDiff.ByLevel(a, b))
            Console.WriteLine($"  level {l.Level}: {l.CommunitiesA} vs {l.CommunitiesB} communities · A→B {l.AToB:F3} · B→A {l.BToA:F3}");
        return 0;
    }

    // ---------------------------------------------------------------- inspect

    public static async Task<int> InspectAsync(IServiceProvider services, int level, int top, CancellationToken ct)
    {
        var reader = new LabStore(services);
        var communities = await reader.ReadCommunitiesAsync(ct);
        if (communities.Count == 0) throw new LabUsageException("The store holds no communities. Run `cluster --seed 42 --out captures/run-a.json` first.");
        var entities = await reader.ReadEntitiesAsync(communities.Where(c => c.Level == level).SelectMany(c => c.EntityIds), ct);
        foreach (var line in HierarchySummary.Inspect(communities, level, top, entities.ToDictionary(e => e.Key, e => e.Value.Degree)))
            Console.WriteLine(line);
        if (!communities.Any(c => c.Level == level))
            Console.WriteLine($"(no communities at level {level}; the stored hierarchy has levels {string.Join(", ", communities.Select(c => c.Level).Distinct().Order())})");
        return 0;
    }
}
