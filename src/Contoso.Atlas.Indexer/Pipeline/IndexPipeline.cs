using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// One attempt at one run: the eight stages in order (parse, chunk, extract, resolve, load, cluster, report, embed),
/// or, for an update, parse and the corpus diff, Section 13.5's five steps, then cluster, report and embed. Progress
/// is flushed to the run record every few seconds and at every stage boundary. A replay ignores the stage outputs of
/// parse through cluster, so every call goes through the response cache.
/// </summary>
public class IndexPipeline
{
    private static readonly string[] ReplayedStages = ["parse", "chunk", "extract", "resolve", "cluster"];

    private readonly IndexRunStore _runs = null!;
    private readonly FileStageOutputStore _outputs = null!;
    private readonly FileDistributedCache _cache = null!;
    private readonly UsageCounter _usage = null!;
    private readonly IReadOnlyList<IIndexStage> _stages = [];
    private readonly IncrementalUpdate _update = null!;
    private readonly IndexRunContextAccessor _accessor = null!;
    private readonly IOptions<IndexingOptions> _options = null!;
    private readonly ILogger<IndexPipeline> _logger = null!;
    private readonly QuarantineStep? _quarantine;

    public IndexPipeline(IndexRunStore runs, FileStageOutputStore outputs, FileDistributedCache cache, UsageCounter usage,
        ParseStage parse, ChunkStage chunk, ExtractStage extract, ResolveStage resolve, LoadStage load,
        ClusterStage cluster, ReportStage report, EmbedStage embed, IncrementalUpdate update,
        IndexRunContextAccessor accessor, IOptions<IndexingOptions> options, ILogger<IndexPipeline> logger,
        QuarantineStep? quarantine = null)
    {
        (_runs, _outputs, _cache, _usage, _update, _accessor, _options, _logger) =
            (runs, outputs, cache, usage, update, accessor, options, logger);
        _quarantine = quarantine;                              // Chapter 20
        _stages = [parse, chunk, extract, resolve, load, cluster, report, embed];
    }

    /// <summary>For test doubles that replace <see cref="RunAsync"/>.</summary>
    protected IndexPipeline()
    {
    }

    public IReadOnlyList<IIndexStage> Stages => _stages;

    public virtual async Task RunAsync(IndexRunRequest request, CancellationToken ct)
    {
        var record = await _runs.BeginAttemptAsync(request.RunId, ct);
        _cache.RemoveOrphanedTemporaryFiles();                 // a crash mid-write leaves a .tmp file, never a torn entry
        _outputs.RemoveOrphanedTemporaryFiles();

        var previous = PreviousRun.None;
        if (request.PreviousRunId is { } previousId)
        {
            var previousRecord = await _runs.GetAsync(previousId, ct)
                ?? throw new InvalidOperationException($"{previousId} has no run record.");
            var keys = await _outputs.GetAsync<Dictionary<string, string>>("run-keys", previousId, ct)
                ?? throw new InvalidOperationException($"{previousId} recorded no stage keys; it didn't complete under Chapter 13's pipeline.");
            previous = new PreviousRun(previousRecord, keys);
        }

        var progress = new StageProgressTracker(_cache, _usage, record.Stages);
        var run = new IndexRunContext(request.RunId, request.CorpusPath, new RunKeyInputs(record.Versions, record.Settings), progress)
        {
            Previous = previous,
        };
        var flushGate = new SemaphoreSlim(1, 1);
        run.FlushAsync = async token =>
        {
            await flushGate.WaitAsync(token);
            try
            {
                foreach (var (stage, counts) in progress.Snapshot()) record.Stages[stage] = counts;
                await _runs.FlushAsync(record.RunId, token);
            }
            finally
            {
                flushGate.Release();
            }
        };
        _accessor.Current = run;

        using var stopFlushing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flushing = FlushPeriodicallyAsync(run, _options.Value.ProgressFlushInterval, stopFlushing.Token);
        using var replay = request.Mode == IndexRunMode.Replay ? _outputs.Ignore(ReplayedStages) : null;
        try
        {
            var stage = _stages.ToDictionary(s => s.Name, StringComparer.Ordinal);
            await StageRunner.RunAsync(stage["parse"], run, ct);
            record.Documents.Clear();
            foreach (var (id, fingerprint) in CorpusDiff.Manifest(run.Documents)) record.Documents[id] = fingerprint;

            if (request.Mode == IndexRunMode.Update)
            {
                var diff = CorpusDiff.Compare(previous.Record!.Documents, run.Documents);
                run.Changes.Diff = CorpusDiffSummary.Of(diff);
                _logger.LogInformation("index.diff {RunId}: {Added} added, {Changed} changed, {Deleted} deleted, {Unchanged} unchanged",
                    run.RunId, diff.Added.Count, diff.Changed.Count, diff.Deleted.Count, diff.Unchanged);
                await _update.ApplyAsync(diff, run, ct);
            }
            else
            {
                foreach (var name in new[] { "chunk", "extract", "resolve", "load" })
                    await StageRunner.RunAsync(stage[name], run, ct);
            }
            // Chapter 20: instruction-like units are withdrawn and what they fed is re-derived (which clusters, reports
            // and embeds); the record lists them, and the review gate holds the run until the list is reviewed.
            var quarantined = _quarantine is null ? [] : await _quarantine.FindAsync(run, ct);
            if (quarantined.Count > 0)
            {
                foreach (var name in new[] { "cluster", "report", "embed" })   // the graph as loaded, before withdrawal
                    await StageRunner.RunAsync(stage[name], run, ct);
                await _quarantine!.ApplyAsync(run, quarantined, ct);
                record.Quarantined = [.. quarantined];
                record.QuarantineReviewed = false;
            }
            else
                foreach (var name in new[] { "cluster", "report", "embed" })
                    await StageRunner.RunAsync(stage[name], run, ct);

            await _outputs.PutAsync("run-keys", run.RunId, run.Keys, ct);
        }
        finally
        {
            await stopFlushing.CancelAsync();
            await flushing;
            await _outputs.PutAsync("changes", run.RunId, run.Changes, CancellationToken.None);
            await run.FlushAsync(CancellationToken.None);       // the worker writes the final status next
            _accessor.Current = null;
        }
    }

    private static async Task FlushPeriodicallyAsync(IndexRunContext run, TimeSpan interval, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(ct))
                await run.FlushAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
