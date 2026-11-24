using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>The versions and settings a new run would record, read from the configuration and the live services.</summary>
public interface IRunConfigurationSource
{
    Task<RunConfiguration> CurrentAsync(CancellationToken ct);
}

/// <summary>
/// Run records as JSON files under Atlas:Indexing:RunsPath (written, flushed and renamed), and the cancellation sources
/// of runs this process executes. Chapter 19 makes the store the queue: the API (another process) writes a Queued
/// record with its request, and the Indexer's worker polls for it, so the indexer can crash, restart or stop without
/// taking questions down. One run executes and one waits; a third request is refused. Records and queues under one
/// lock, so a refused request leaves no record behind and a refused resume leaves the run resumable. The store also
/// holds the query lease the API renews while questions are in flight (Section 19.1).
/// </summary>
public sealed class IndexRunStore(IRunConfigurationSource configuration, IOptions<IndexingOptions> options, TimeProvider time)
{
    public const string RunIdPrefix = "atlas-index-r";

    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _tracked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IndexRunRecord> _open = new(StringComparer.Ordinal);

    private string Root => options.Value.RunsPath;

    public async Task<QueueResult> TryQueueAsync(StartIndexRun body, CancellationToken ct)
    {
        await _queue.WaitAsync(ct);
        try
        {
            if ((await ListAsync(ct)).Any(r => r.Status == IndexRunStatus.Queued))
                return new QueueResult(null, null);                                  // one runs, one waits, the rest are refused

            if (body.ResumeRunId is { } resumeId)
            {
                if (await GetAsync(resumeId, ct) is not { } record) return new QueueResult(null, $"RunId ({resumeId} has no record)");
                var allowed = body.Replay
                    ? record.Status == IndexRunStatus.Completed
                    : record.Status is IndexRunStatus.Interrupted or IndexRunStatus.Cancelled or IndexRunStatus.Failed;
                if (!allowed) return new QueueResult(null, $"Status ({record.Status})");
                var current = await configuration.CurrentAsync(ct);
                if (RunComparison.FirstDifference(record.Versions, record.Settings, current) is { } field)
                    return new QueueResult(null, field);                              // nothing written: still resumable

                var request = new IndexRunRequest(record.RunId, CorpusPath(record.CorpusVersion),
                    body.Replay ? IndexRunMode.Replay : record.PreviousRunId is null ? IndexRunMode.Resume : IndexRunMode.Update,
                    record.PreviousRunId);
                record.Status = IndexRunStatus.Queued;
                record.Request = request;
                record.CancelRequested = false;
                await SaveAsync(record, ct);
                return new QueueResult(request, null);
            }

            if (body.Corpus is not { Length: > 0 } corpus) return new QueueResult(null, "Corpus (a new run or an update names a corpus folder)");
            if (!Directory.Exists(corpus)) return new QueueResult(null, $"Corpus ({corpus} doesn't exist)");
            if (body.PreviousRunId is { } previousId
                && await GetAsync(previousId, ct) is not { Status: IndexRunStatus.Completed })
                return new QueueResult(null, $"PreviousRunId ({previousId} isn't a completed run)");

            var configured = await configuration.CurrentAsync(ct);
            var runId = await NextRunIdAsync(ct);
            var created = new IndexRunRecord
            {
                RunId = runId,
                CorpusVersion = CorpusVersionOf(corpus),
                PreviousRunId = body.PreviousRunId,
                Versions = configured.Versions,
                Settings = configured.Settings,
                Status = IndexRunStatus.Queued,
            };
            var queued = new IndexRunRequest(runId, Path.GetFullPath(corpus),
                body.PreviousRunId is null ? IndexRunMode.New : IndexRunMode.Update, body.PreviousRunId);
            created.Request = queued;
            await SaveAsync(created, ct);
            return new QueueResult(queued, null);
        }
        finally
        {
            _queue.Release();
        }
    }

    public async Task<IndexRunRecord?> GetAsync(string runId, CancellationToken ct)
    {
        var path = PathFor(runId);
        if (!File.Exists(path)) return null;
        await _write.WaitAsync(ct);
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<IndexRunRecord>(stream, FileStageOutputStore.Json, ct);
        }
        finally
        {
            _write.Release();
        }
    }

    public async Task<IReadOnlyList<IndexRunRecord>> ListAsync(CancellationToken ct)
    {
        if (!Directory.Exists(Root)) return [];
        var records = new List<IndexRunRecord>();
        foreach (var file in Directory.EnumerateFiles(Root, RunIdPrefix + "*.json"))
            if (await GetAsync(Path.GetFileNameWithoutExtension(file), ct) is { } record) records.Add(record);
        return [.. records.OrderBy(r => RunNumber(r.RunId))];
    }

    public bool Cancel(string runId)
    {
        if (!_tracked.TryGetValue(runId, out var cancel)) return false;
        cancel.Cancel();
        return true;
    }

    /// <summary>
    /// Chapter 19: cancels a run this process executes, or flags a Queued or Running record for the worker in another
    /// process, which polls the flag every Atlas:Serving:PollInterval and cancels the run's token. False when the run
    /// doesn't exist or has ended.
    /// </summary>
    public async Task<bool> RequestCancelAsync(string runId, CancellationToken ct)
    {
        if (Cancel(runId)) return true;
        if (await GetAsync(runId, ct) is not { Status: IndexRunStatus.Queued or IndexRunStatus.Running } record) return false;
        if (_open.TryGetValue(runId, out var open)) open.CancelRequested = true;
        record.CancelRequested = true;
        await SaveAsync(record, ct);
        return true;
    }

    /// <summary>The oldest Queued record's request, or null when nothing waits (the worker's poll).</summary>
    public async Task<IndexRunRequest?> NextQueuedAsync(CancellationToken ct) =>
        (await ListAsync(ct)).FirstOrDefault(r => r.Status == IndexRunStatus.Queued && r.Request is not null)?.Request;

    /// <summary>True while a run is queued or running: answers then read a store between stages (Chapter 19).</summary>
    public async Task<bool> IsRunInFlightAsync(CancellationToken ct) =>
        (await ListAsync(ct)).Any(r => r.Status is IndexRunStatus.Queued or IndexRunStatus.Running);

    /// <summary>The newest completed run's id, which keys the answer cache; null before the first run.</summary>
    public async Task<string?> LatestCompletedRunIdAsync(CancellationToken ct) =>
        (await ListAsync(ct)).LastOrDefault(r => r.Status == IndexRunStatus.Completed)?.RunId;

    // ---------------------------------------------------------------- Chapter 19: the query lease

    private string LeasePath => Path.Combine(Root, "query-lease.json");

    /// <summary>A question in flight renews the lease (every 10 s; it expires 30 s after the last renewal).</summary>
    public async Task RenewLeaseAsync(TimeSpan expiry, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Root);
            var now = time.GetUtcNow();
            var temp = $"{LeasePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new QueryLeaseRecord(now, now + expiry), FileStageOutputStore.Json), ct);
            File.Move(temp, LeasePath, overwrite: true);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>When any question last renewed the lease; null if no question ever has.</summary>
    public async Task<DateTimeOffset?> LastLeaseRenewalAsync(CancellationToken ct)
    {
        if (!File.Exists(LeasePath)) return null;
        await _write.WaitAsync(ct);
        try
        {
            return JsonSerializer.Deserialize<QueryLeaseRecord>(await File.ReadAllTextAsync(LeasePath, ct), FileStageOutputStore.Json)?.Renewed;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            _write.Release();
        }
    }

    public void Track(string runId, CancellationTokenSource cancel) => _tracked[runId] = cancel;

    public void Untrack(string runId) => _tracked.TryRemove(runId, out _);

    /// <summary>
    /// "Running" records left by an earlier process become Interrupted, and so resumable. Queued records stay queued:
    /// from Chapter 19 the store is the queue, and the API may have queued a run while the Indexer was down.
    /// </summary>
    public async Task MarkAbandonedAsInterruptedAsync(CancellationToken ct)
    {
        foreach (var record in await ListAsync(ct))
        {
            if (record.Status is not IndexRunStatus.Running || _tracked.ContainsKey(record.RunId)) continue;
            CloseAttempt(record, IndexRunStatus.Interrupted, "abandoned by an earlier process");
            record.Status = IndexRunStatus.Interrupted;
            await SaveAsync(record, ct);
        }
    }

    /// <summary>Marks the run Running with a new attempt and keeps the record in memory for progress flushes.</summary>
    public async Task<IndexRunRecord> BeginAttemptAsync(string runId, CancellationToken ct)
    {
        var record = await GetAsync(runId, ct) ?? throw new InvalidOperationException($"{runId} has no run record.");
        record.Status = IndexRunStatus.Running;
        record.Attempts.Add(new RunAttempt(time.GetUtcNow(), null, IndexRunStatus.Running, null));
        _open[runId] = record;
        await SaveAsync(record, ct);
        return record;
    }

    /// <summary>Writes the open record (progress counters, manifest) as it stands.</summary>
    public async Task FlushAsync(string runId, CancellationToken ct)
    {
        if (_open.TryGetValue(runId, out var record)) await SaveAsync(record, ct);
    }

    public async Task FinishAttemptAsync(string runId, IndexRunStatus status, string? error, CancellationToken ct)
    {
        var record = _open.TryRemove(runId, out var open) ? open : await GetAsync(runId, ct);
        if (record is null) return;
        CloseAttempt(record, status, error);
        record.Status = status;
        await SaveAsync(record, ct);
    }

    private void CloseAttempt(IndexRunRecord record, IndexRunStatus status, string? error)
    {
        var now = time.GetUtcNow();
        if (record.Attempts.Count > 0 && record.Attempts[^1].Ended is null)
            record.Attempts[^1] = record.Attempts[^1] with { Ended = now, Status = status, Error = error };
        else
            record.Attempts.Add(new RunAttempt(now, now, status, error));
    }

    private async Task SaveAsync(IndexRunRecord record, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Root);
            var path = PathFor(record.RunId);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(file, record, FileStageOutputStore.Json, ct);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task<string> NextRunIdAsync(CancellationToken ct)
    {
        var runs = await ListAsync(ct);
        return $"{RunIdPrefix}{(runs.Count == 0 ? 1 : runs.Max(r => RunNumber(r.RunId)) + 1)}";
    }

    private static int RunNumber(string runId) =>
        int.TryParse(runId.AsSpan(RunIdPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private string PathFor(string runId) =>
        Path.Combine(Root, string.Concat(runId.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' ? ch : '_')) + ".json");

    /// <summary>"atlas-corpus v1.0" for a folder named atlas-corpus-v1.0.</summary>
    public static string CorpusVersionOf(string corpusPath)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(corpusPath)));
        var at = name.LastIndexOf("-v", StringComparison.Ordinal);
        return at < 0 ? name : $"{name[..at]} {name[(at + 1)..]}";
    }

    /// <summary>The folder a recorded corpus version came from, under Atlas:Indexing:CorpusRoot.</summary>
    public string CorpusPath(string corpusVersion) =>
        Path.GetFullPath(Path.Combine(options.Value.CorpusRoot, corpusVersion.Replace(" v", "-v", StringComparison.Ordinal)));
}

/// <summary>The query lease as the run store keeps it: when it was last renewed and when it expires.</summary>
public sealed record QueryLeaseRecord(DateTimeOffset Renewed, DateTimeOffset Expires);
