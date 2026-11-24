using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;

namespace Contoso.Atlas.Core.Llm;

public sealed class FileDistributedCache(string root) : IDistributedCache
{
    private long _hits, _misses;
    public (long Hits, long Misses) Counts => (Interlocked.Read(ref _hits), Interlocked.Read(ref _misses));

    /// <summary>The cache folder: two-character subfolders of entries, plus scopes/ with one .keys file per scope.</summary>
    public string Root => root;

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        string path = PathFor(key, out string name);
        if (!File.Exists(path)) { Interlocked.Increment(ref _misses); return null; }
        Interlocked.Increment(ref _hits);
        await RecordScopeAsync(name, token);       // a hit under a new unit id is indexed too
        return await File.ReadAllBytesAsync(path, token);
    }

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options,
                               CancellationToken token = default)
    {
        string path = PathFor(key, out string name);
        await RecordScopeAsync(name, token);       // index the key before the entry exists

        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                                               FileShare.None, 4096, useAsync: true))
        {
            await file.WriteAsync(value, token);
            file.Flush(flushToDisk: true);         // data reaches the disk before the rename
        }
        File.Move(temp, path, overwrite: true);    // readers see a whole entry or none
    }

    private async Task RecordScopeAsync(string name, CancellationToken token)
    {
        if (CacheScope.Current is not { } scope) return;
        string dir = Path.Combine(root, "scopes");
        Directory.CreateDirectory(dir);
        await File.AppendAllTextAsync(Path.Combine(dir, scope + ".keys"), name + "\n", token);
    }

    private string PathFor(string key, out string name)
    {
        name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        string dir = Path.Combine(root, name[..2]);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    // The synchronous members repeat the steps above with synchronous file calls, never by blocking on the async ones.

    public byte[]? Get(string key)
    {
        string path = PathFor(key, out string name);
        if (!File.Exists(path)) { Interlocked.Increment(ref _misses); return null; }
        Interlocked.Increment(ref _hits);
        RecordScope(name);
        return File.ReadAllBytes(path);
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        string path = PathFor(key, out string name);
        RecordScope(name);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(value);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public void Remove(string key) => File.Delete(PathFor(key, out _));

    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        Remove(key);
        return Task.CompletedTask;
    }

    public void Refresh(string key)
    {
    }

    public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

    private void RecordScope(string name)
    {
        if (CacheScope.Current is not { } scope) return;
        string dir = Path.Combine(root, "scopes");
        Directory.CreateDirectory(dir);
        File.AppendAllText(Path.Combine(dir, scope + ".keys"), name + "\n");
    }

    // ---------------------------------------------------------------- maintenance (Sections 13.3 and 13.5)

    /// <summary>Deletes the .tmp files a crash mid-write left behind; run at startup. Returns how many it deleted.</summary>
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

    /// <summary>The number of complete entries in the folder (scope index files and .tmp files excluded).</summary>
    public int EntryCount() =>
        !Directory.Exists(root) ? 0
        : Directory.EnumerateDirectories(root).Where(d => Path.GetFileName(d) != "scopes")
            .Sum(d => Directory.EnumerateFiles(d).Count(f => !f.EndsWith(".tmp", StringComparison.Ordinal)));

    /// <summary>The hashed entry names recorded under a scope, or an empty list when the scope has no index file.</summary>
    public IReadOnlyList<string> KeysInScope(string scope)
    {
        string path = Path.Combine(root, "scopes", scope + ".keys");
        return File.Exists(path)
            ? [.. File.ReadAllLines(path).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal)]
            : [];
    }

    /// <summary>
    /// Deletes every entry recorded under <paramref name="scope"/> and then its index file (Section 13.5's erasure of a
    /// deleted document's extraction replies). An index line whose entry was never written is skipped. Returns the
    /// number of entries deleted.
    /// </summary>
    public int EvictScope(string scope)
    {
        int removed = 0;
        foreach (var name in KeysInScope(scope))
        {
            string path = Path.Combine(root, name[..2], name);
            if (!File.Exists(path)) continue;
            File.Delete(path);
            removed++;
        }
        File.Delete(Path.Combine(root, "scopes", scope + ".keys"));
        return removed;
    }

    /// <summary>True when a scope index file exists for <paramref name="scope"/>.</summary>
    public bool HasScope(string scope) => File.Exists(Path.Combine(root, "scopes", scope + ".keys"));
}
