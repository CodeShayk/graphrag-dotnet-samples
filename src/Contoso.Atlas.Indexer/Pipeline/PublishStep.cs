using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Security;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>The run that serves questions, the run it replaced, and the store it lives in.</summary>
public sealed record PublishedRun(string RunId, string? ReplacedRunId, DateTimeOffset Published, string Store);

/// <summary>
/// Chapter 20: each run's own store. A new run never writes into the store the API reads: on PostgreSQL it builds in
/// a second database (atlas_r3 for atlas-index-r3, created as a copy of the previous run's with CREATE DATABASE …
/// TEMPLATE for an update); on Neo4j 5.26 Community, which allows one user database, in a second container whose Bolt
/// URI is Atlas:Storage:Neo4j:RunUris:&lt;runId&gt;.
/// </summary>
public static class RunStoreTargets
{
    public static string DatabaseFor(string runId) =>
        "atlas_" + new string([.. runId.Replace(IndexRunStore.RunIdPrefix, "r", StringComparison.Ordinal)
            .Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_')]);

    /// <summary>Points the storage options at a run's store (the API at the published run, the gate at the run it checks).</summary>
    public static void Apply(StorageOptions storage, IConfiguration config, string runId)
    {
        if (storage.Provider == "PostgreSql" && storage.PostgreSql.ConnectionString != "")
            storage.PostgreSql.ConnectionString = new NpgsqlConnectionStringBuilder(storage.PostgreSql.ConnectionString)
                { Database = DatabaseFor(runId) }.ConnectionString;
        else if (storage.Provider == "Neo4j" && config[$"Atlas:Storage:Neo4j:RunUris:{runId}"] is { Length: > 0 } uri)
            storage.Neo4j.Uri = uri;
    }

    public static string Describe(StorageOptions storage, IConfiguration config, string runId) =>
        storage.Provider == "PostgreSql" ? $"PostgreSQL database {DatabaseFor(runId)}"
        : config[$"Atlas:Storage:Neo4j:RunUris:{runId}"] is { Length: > 0 } uri ? $"Neo4j at {uri}"
        : $"Neo4j at {storage.Neo4j.Uri} (no Atlas:Storage:Neo4j:RunUris:{runId}: the run shares the serving store)";

    /// <summary>The SQL that gives an update its own database, copied from the run it updates (run by an administrator).</summary>
    public static string CopySql(string runId, string previousRunId) =>
        $"CREATE DATABASE {DatabaseFor(runId)} TEMPLATE {DatabaseFor(previousRunId)};";
}

/// <summary>
/// Chapter 20: publishing repoints the query API at a run that passed the review gate. It writes
/// index/runs/published.json; the API reads it at startup to choose its store and on every question to key and
/// clear its answer cache (every cached answer of the replaced run becomes unreachable, so the cache is cleared rather
/// than left to its 24-hour expiry). The replaced store must be dropped once the new one serves, or erased documents
/// survive in it: the step returns the statement (PostgreSQL) or the container to remove (Neo4j).
/// </summary>
public sealed class PublishStep(IOptions<IndexingOptions> indexing, TimeProvider time)
{
    public string Path => System.IO.Path.Combine(indexing.Value.RunsPath, "published.json");

    public async Task<PublishedRun?> CurrentAsync(CancellationToken ct) =>
        File.Exists(Path) ? JsonSerializer.Deserialize<PublishedRun>(await File.ReadAllTextAsync(Path, ct), FileStageOutputStore.Json) : null;

    public async Task<(PublishedRun Published, string DropReplaced)> PublishAsync(ReviewGateResult gate, string store, CancellationToken ct)
    {
        if (!gate.Passed) throw new InvalidOperationException($"{gate.RunId} didn't pass the review gate; the previous run keeps serving.");
        var replaced = (await CurrentAsync(ct))?.RunId ?? gate.PreviousRunId;
        var published = new PublishedRun(gate.RunId, replaced, time.GetUtcNow(), store);
        Directory.CreateDirectory(indexing.Value.RunsPath);
        var temp = $"{Path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(published, FileStageOutputStore.Json), ct);
        File.Move(temp, Path, overwrite: true);
        var drop = replaced is null ? ""
            : $"Drop the replaced store once {gate.RunId} serves: DROP DATABASE {RunStoreTargets.DatabaseFor(replaced)}; (PostgreSQL), " +
              $"or remove the Neo4j container and volume behind Atlas:Storage:Neo4j:RunUris:{replaced}.";
        return (published, drop);
    }
}
