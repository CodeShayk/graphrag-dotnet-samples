using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// POST /api/index/runs, GET /api/index/runs/{runId} and POST /api/index/runs/{runId}/cancel. Chapter 13 mapped them in
/// the Indexer beside the worker; Chapter 19 maps them in Contoso.Atlas.Api, which writes Queued records that the
/// Indexer's worker polls for.
/// </summary>
public static class IndexRunEndpoints
{
    public static IEndpointRouteBuilder MapIndexRuns(this IEndpointRouteBuilder app)
    {
        var runs = app.MapGroup("/api/index/runs");

        runs.MapPost("/", async (StartIndexRun body, IndexRunStore store, CancellationToken ct) =>
        {
            // A new run, or a resume whose versions match; recorded and queued under one lock.
            QueueResult result = await store.TryQueueAsync(body, ct);
            return result switch
            {
                { Request: { } request } =>
                    Results.Accepted($"/api/index/runs/{request.RunId}", new { request.RunId }),
                { MismatchedField: { } field } =>
                    Results.Conflict(new { error = $"Cannot resume: {field} differs from the run record." }),
                _ => Results.Conflict(new { error = "A run is already waiting." })
            };
        });

        runs.MapGet("/{runId}", async (string runId, IndexRunStore store, CancellationToken ct) =>
            await store.GetAsync(runId, ct) is { } record ? Results.Ok(record) : Results.NotFound());

        runs.MapPost("/{runId}/cancel", async (string runId, IndexRunStore store, CancellationToken ct) =>
            await store.RequestCancelAsync(runId, ct) ? Results.Accepted() : Results.NotFound());

        return app;
    }
}
