using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// One JSON file per key under &lt;root&gt;/&lt;stage&gt;/, written to a temporary file, flushed and renamed like the
/// response cache (Listing 13.3), so a crash leaves a whole output or none. A replay (Section 13.3) ignores the
/// existing outputs of the stages it reruns: <see cref="HasAsync"/> answers false for them, so the work is done again,
/// while reads and writes still work (a later stage reads what the replayed stage wrote).
/// </summary>
public sealed class FileStageOutputStore(string root) : IStageOutputStore
{
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    private volatile IReadOnlySet<string> _ignored = new HashSet<string>();

    public string Root => root;

    /// <summary>Until the returned handle is disposed, outputs of <paramref name="stages"/> count as missing.</summary>
    public IDisposable Ignore(IEnumerable<string> stages)
    {
        _ignored = stages.ToHashSet(StringComparer.Ordinal);
        return new Restore(this);
    }

    public Task<bool> HasAsync(string stage, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(!_ignored.Contains(stage) && File.Exists(PathFor(stage, key)));
    }

    public async Task<T?> GetAsync<T>(string stage, string key, CancellationToken ct)
    {
        var path = PathFor(stage, key);
        if (!File.Exists(path)) return default;
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct);
    }

    public async Task PutAsync<T>(string stage, string key, T value, CancellationToken ct)
    {
        var path = PathFor(stage, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(file, value, Json, ct);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public Task RemoveAsync(string stage, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        File.Delete(PathFor(stage, key));
        return Task.CompletedTask;
    }

    /// <summary>The keys stored for a stage that start with <paramref name="prefix"/> (stage keys start with their item id).</summary>
    public IReadOnlyList<string> KeysWithPrefix(string stage, string prefix)
    {
        var dir = Path.Combine(root, stage);
        var safe = Safe(prefix);
        return !Directory.Exists(dir) ? []
            : [.. Directory.EnumerateFiles(dir, "*.json")
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .Where(k => k.StartsWith(safe, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)];
    }

    /// <summary>Deletes the .tmp files a crash mid-write left behind.</summary>
    public int RemoveOrphanedTemporaryFiles()
    {
        if (!Directory.Exists(root)) return 0;
        int removed = 0;
        foreach (var temp in Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories))
        {
            File.Delete(temp);
            removed++;
        }
        return removed;
    }

    private string PathFor(string stage, string key) => Path.Combine(root, Safe(stage), Safe(key) + ".json");

    private static string Safe(string name) =>
        string.Concat(name.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_' or '@' ? ch : '_'));

    private sealed class Restore(FileStageOutputStore store) : IDisposable
    {
        public void Dispose() => store._ignored = new HashSet<string>();
    }
}
