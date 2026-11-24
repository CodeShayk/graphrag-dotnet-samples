using System.Diagnostics;
using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter09;

/// <summary>
/// The load command: EnsureSchemaAsync, then documents, text units, entities, mentions and relationships in that
/// order, with the elapsed time per stage, the counts per label or table and the weight sum after each load.
/// --twice loads again and checks that nothing changed.
/// </summary>
public static class LoadLab
{
    public static async Task<int> LoadAsync(IServiceProvider services, bool twice, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var store = services.GetRequiredService<IGraphStore>();
        var counts = services.GetRequiredService<IGraphCounts>();
        var input = await LabGraph.LoadAsync(services.GetRequiredService<StructureAwareChunker>(), ct);

        await store.EnsureSchemaAsync(ct);
        var server = await counts.ServerAsync(ct);
        var setup = $"{Environment.MachineName} · {server} · BatchSize {options.BatchSize} · " +
                    $"{input.Documents.Count} documents, {input.Units.Count} text units, {input.Graph.Entities.Count} entities, " +
                    $"{input.Graph.Mentions.Count} mentions, {input.Graph.Relationships.Count} relationships from " +
                    $"{LabGraph.Chapter08Folder}/captures/{LabGraph.GraphFile} ({input.Setup}) · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        if (input.Graph.SkippedMentions > 0)
            Console.WriteLine($"({input.Graph.SkippedMentions} mentions point at text units the corpus no longer produces; they were skipped.)");

        var loads = new List<object>();
        var snapshots = new List<LoadSnapshot>();
        for (int pass = 1; pass <= (twice ? 2 : 1); pass++)
        {
            Console.WriteLine();
            Console.WriteLine($"Load {pass}");
            var timings = new List<(string Stage, double Seconds)>
            {
                await TimeAsync("documents", () => store.UpsertDocumentsAsync(input.Documents, ct)),
                await TimeAsync("text units", () => store.UpsertTextUnitsAsync(input.Units, ct)),
                await TimeAsync("entities", () => store.UpsertEntitiesAsync(input.Graph.Entities, ct)),
                await TimeAsync("mentions", () => store.UpsertMentionsAsync(input.Graph.Mentions, ct)),
                await TimeAsync("relationships", () => store.UpsertRelationshipsAsync(input.Graph.Relationships, ct)),
            };
            var snapshot = await counts.SnapshotAsync(ct);
            snapshots.Add(snapshot);
            Console.WriteLine($"  counts: {snapshot}");
            loads.Add(new
            {
                pass,
                stages = timings.Select(t => new { t.Stage, seconds = Math.Round(t.Seconds, 3) }),
                counts = snapshot.Counts.Select(c => new { c.Name, c.Count }),
                weightSum = LoadSnapshot.Round(snapshot.WeightSum),
            });
        }

        var identical = snapshots.Count < 2 || snapshots[0].Matches(snapshots[1]);
        if (twice)
        {
            Console.WriteLine();
            Console.WriteLine(identical
                ? "Second load: every count and the weight sum are identical. The load is idempotent."
                : "Second load: the counts or the weight sum changed. Something appended or incremented instead of upserting.");
        }

        var path = Path.Combine(LabPaths.CapturesDirectory, $"load-{options.Provider.ToLowerInvariant()}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { setup, loads, identical }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
        return identical ? 0 : 1;

        static async Task<(string, double)> TimeAsync(string stage, Func<Task> load)
        {
            var clock = Stopwatch.StartNew();
            await load();
            Console.WriteLine($"  {stage,-14} {clock.Elapsed.TotalSeconds,8:F3} s");
            return (stage, clock.Elapsed.TotalSeconds);
        }
    }
}
