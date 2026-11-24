using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Indexer.Pipeline;

public sealed class IndexWorker(
    Channel<IndexRunRequest> requests, IndexRunStore runs, IndexPipeline pipeline,
    ILogger<IndexWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await runs.MarkAbandonedAsInterruptedAsync(stoppingToken);   // "Queued" or "Running" from an earlier process

        await foreach (IndexRunRequest request in requests.Reader.ReadAllAsync(stoppingToken))
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            runs.Track(request.RunId, cancel);                // the cancel endpoint triggers this source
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
            // The run's token may already be cancelled; the final record must still be written.
            await runs.FinishAttemptAsync(request.RunId, status, error, CancellationToken.None);
            runs.Untrack(request.RunId);
        }
    }
}
