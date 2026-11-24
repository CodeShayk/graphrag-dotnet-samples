using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// Listing 19.2: the indexer yields to questions and to the query hours. Batch work (index runs, Chapter 18's
/// evaluation runs) calls <see cref="WaitForGpuAsync"/> before each model call. It returns inside
/// Atlas:Serving:BatchWindow once no query lease has been renewed for QuietPeriod (60 s); otherwise it polls every
/// PollInterval. Quiet is read from the run store, so every consumer gets the same answer and the method keeps no timer.
/// </summary>
public sealed class GpuSchedule(IndexRunStore runStore, IOptions<ServingOptions> options, TimeProvider time, ILogger<GpuSchedule> logger)
{
    private volatile bool paused;                           // singleton state, for logging only

    public bool Paused => paused;

    public async Task WaitForGpuAsync(CancellationToken ct)
    {
        while (true)
        {
            var now = time.GetUtcNow();
            var last = await runStore.LastLeaseRenewalAsync(ct);   // null if never leased
            var inWindow = InBatchWindow(time.GetLocalNow());

            if (inWindow && (last is null || now - last >= options.Value.QuietPeriod))
            {
                if (paused) { paused = false; logger.LogInformation("index.resume"); }
                return;                                     // 60 s since the last renewal
            }
            if (!paused)
            {
                paused = true;
                logger.LogInformation("index.pause {Reason}",
                    inWindow ? "query lease" : "outside batch window");
            }
            await Task.Delay(options.Value.PollInterval, time, ct);
        }
    }
    // ExtractStage consumer: await schedule.WaitForGpuAsync(token); then ExtractAsync as before

    public bool InBatchWindow(DateTimeOffset localNow) =>
        ServingOptions.InWindow(options.Value.BatchWindow, TimeOnly.FromDateTime(localNow.DateTime));
}

/// <summary>
/// Chapter 19: the API side of the lease. Every question in flight holds one; while any is held the lease is renewed
/// every LeaseRenewal (10 s) with an expiry of LeaseExpiry (30 s). A crashed API stops renewing, so the indexer resumes
/// QuietPeriod after the last renewal either way.
/// </summary>
public sealed class QueryLeases(IndexRunStore runStore, IOptions<ServingOptions> options, ILogger<QueryLeases> logger) : IDisposable
{
    private readonly Lock _gate = new();
    private int _held;
    private CancellationTokenSource? _renewing;

    public int Held { get { lock (_gate) return _held; } }

    /// <summary>Holds a lease until the returned handle is disposed.</summary>
    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        await runStore.RenewLeaseAsync(options.Value.LeaseExpiry, ct);
        lock (_gate)
        {
            if (_held++ == 0)
            {
                _renewing = new CancellationTokenSource();
                _ = RenewAsync(_renewing.Token);
            }
        }
        return new Handle(this);
    }

    private async Task RenewAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(options.Value.LeaseRenewal);
            while (await timer.WaitForNextTickAsync(ct))
                await runStore.RenewLeaseAsync(options.Value.LeaseExpiry, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning(ex, "query.lease renewal failed"); }
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_held > 0) return;
            _renewing?.Cancel();
            _renewing?.Dispose();
            _renewing = null;
        }
    }

    public void Dispose()
    {
        lock (_gate) { _renewing?.Cancel(); _renewing?.Dispose(); _renewing = null; }
    }

    private sealed class Handle(QueryLeases owner) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(); }
    }
}
