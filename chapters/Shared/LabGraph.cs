using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Labs;

/// <summary>Everything Chapter 9 loads: the distinct documents, their text units and Chapter 8's graph in storage records.</summary>
public sealed record LabGraphInput(
    string Setup, IReadOnlyList<Document> Documents, IReadOnlyList<TextUnit> Units, ResolvedGraph Resolved, StorageGraph Graph);

/// <summary>
/// Reads Chapter 8's resolved graph (chapters/Chapter08-Entity-Resolution/captures/graph.json), the Chapter 7 unit
/// flags behind it (when that capture exists) and the corpus's documents and text units (parsed and chunked again,
/// which reproduces the same unit ids), and maps the graph onto the storage contract.
/// </summary>
public static class LabGraph
{
    public const string Chapter08Folder = "Chapter08-Entity-Resolution";
    public const string GraphFile = "graph.json";

    public static string GraphPath => Path.Combine(LabPaths.ChapterCaptures(Chapter08Folder), GraphFile);

    public static async Task<(string Setup, ResolvedGraph Graph)> ReadResolvedAsync(CancellationToken ct)
    {
        if (!File.Exists(GraphPath))
            throw new LabUsageException(
                $"'{GraphPath}' doesn't exist. Run Chapter 8's lab first: " +
                "dotnet run --project chapters/Chapter08-Entity-Resolution -- resolve --report");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(GraphPath, ct));
        var setup = json.RootElement.TryGetProperty("setup", out var s) ? s.GetString() ?? "" : "";
        var graph = json.RootElement.GetProperty("graph").Deserialize<ResolvedGraph>(LabCorpus.Json)
                    ?? throw new LabUsageException($"'{GraphPath}' holds no graph.");
        return (setup, graph);
    }

    /// <summary>Chapter 7's flags per text unit, or an empty map when the full-run capture isn't there.</summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadUnitFlagsAsync(CancellationToken ct)
    {
        var path = Path.Combine(LabPaths.ChapterCaptures(ExtractionCapture.Chapter07Folder), ExtractionCapture.FullRunFile);
        if (!File.Exists(path)) return new Dictionary<string, IReadOnlyList<string>>();
        var (_, records) = await ExtractionCapture.ReadAsync(path, ct);
        return records.GroupBy(r => r.UnitId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.SelectMany(r => r.Flags).Distinct().Order(StringComparer.Ordinal)]);
    }

    public static async Task<LabGraphInput> LoadAsync(StructureAwareChunker chunker, CancellationToken ct)
    {
        var (setup, resolved) = await ReadResolvedAsync(ct);
        var flags = await ReadUnitFlagsAsync(ct);
        var (run, units) = await LabUnits.ChunkCorpusAsync(LabPaths.Corpus(null), chunker, ct);
        var graph = ResolvedGraphMapping.ToStorage(resolved, units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal), flags);
        return new LabGraphInput(setup, run.Distinct, units, resolved, graph);
    }

    /// <summary>The aliases Chapter 10 embeds: the distinct mention names Chapter 8 resolved into each entity, minus its own name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Aliases(ResolvedGraph graph) =>
        graph.Entities.ToDictionary(e => e.Id, e => (IReadOnlyList<string>)[.. e.Names
            .Where(n => !string.Equals(n, e.Name, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)]);
}
