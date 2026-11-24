using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Security;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// Chapter 20: the erasure log, index/erasure-log.jsonl beside Atlas:Indexing:RunsPath. The erasure cascade appends each
/// deleted DOC- id with its text-unit ids (ids only, never text). Listings 20.3 and 20.4 count what still points at
/// them, and after any restore the log is replayed, because a backup taken before an erasure brings the document back.
/// </summary>
public sealed class ErasureLog(IOptions<IndexingOptions> options, TimeProvider time)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Path => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(options.Value.RunsPath)))!,
        "erasure-log.jsonl");

    public async Task AppendAsync(string documentId, IReadOnlyList<string> unitIds, string runId, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(new ErasureLogEntry(documentId, unitIds, time.GetUtcNow(), runId), FileStageOutputStore.Json) + "\n";
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            await File.AppendAllTextAsync(Path, line, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ErasureLogEntry>> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(Path)) return [];
        await _gate.WaitAsync(ct);
        try
        {
            return [.. (await File.ReadAllLinesAsync(Path, ct)).Where(l => l.Length > 0)
                .Select(l => JsonSerializer.Deserialize<ErasureLogEntry>(l, FileStageOutputStore.Json)!)];
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// After a restore: deletes every logged document the store holds again (with its units, mentions and
    /// provenance) and returns the ids it had to delete; orphans are left to the next update's sweep.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReplayAsync(IGraphStore store, CancellationToken ct)
    {
        var restored = new List<string>();
        foreach (var entry in (await ReadAsync(ct)).DistinctBy(e => e.DocumentId))
        {
            var removed = await store.DeleteDocumentAsync(entry.DocumentId, ct);
            if (removed.RemovedTextUnitIds.Count > 0) restored.Add(entry.DocumentId);
        }
        return restored;
    }
}
