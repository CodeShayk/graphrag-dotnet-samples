using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Contoso.Atlas.Indexer.Pipeline;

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

        runs.MapPost("/{runId}/cancel", (string runId, IndexRunStore store) =>
            store.Cancel(runId) ? Results.Accepted() : Results.NotFound());

        return app;
    }
}
