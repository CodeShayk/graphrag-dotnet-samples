using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// Runs one index run at a time. Chapter 13 read requests from an in-process channel; from Chapter 19 the worker polls
/// the run store for Queued records (written by the API in another process) every Atlas:Serving:PollInterval, and
/// polls the running record's cancellation flag at the same interval and cancels the run's token when it is set, so a
/// cancel from the API stops the run wherever its next awaited call observes the token.
/// </summary>
public sealed class IndexWorker(
    IndexRunStore runs, IndexPipeline pipeline, IOptions<ServingOptions> serving, TimeProvider time,
    ILogger<IndexWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await runs.MarkAbandonedAsInterruptedAsync(stoppingToken);   // "Running" from an earlier process

        while (!stoppingToken.IsCancellationRequested)
        {
            IndexRunRequest? request;
            try
            {
                request = await runs.NextQueuedAsync(stoppingToken);
                if (request is null)
                {
                    await Task.Delay(serving.Value.PollInterval, time, stoppingToken);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            runs.Track(request.RunId, cancel);                // a cancel in this process triggers this source
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var watcher = WatchCancelFlagAsync(request.RunId, cancel, watching.Token);
            (IndexRunStatus status, string? error) = (IndexRunStatus.Completed, null);
            try
            {
                await pipeline.RunAsync(request, cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                status = stoppingToken.IsCancellationRequested
                    ? IndexRunStatus.Interrupted : IndexRunStatus.Cancelled;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Index run {RunId} failed", request.RunId);
                (status, error) = (IndexRunStatus.Failed, ex.Message);
            }
            await watching.CancelAsync();
            await watcher.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // The run's token may already be cancelled; the final record must still be written.
            await runs.FinishAttemptAsync(request.RunId, status, error, CancellationToken.None);
            runs.Untrack(request.RunId);
        }
    }

    /// <summary>The API's cancel endpoint sets the record's flag; this turns it into the run's cancellation.</summary>
    private async Task WatchCancelFlagAsync(string runId, CancellationTokenSource cancel, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(serving.Value.PollInterval, time, ct);
            if (await runs.GetAsync(runId, ct) is { CancelRequested: true })
            {
                logger.LogInformation("index.cancel {RunId}", runId);
                await cancel.CancelAsync();
                return;
            }
        }
    }
}
