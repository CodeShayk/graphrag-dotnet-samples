using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Indexer.Pipeline;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Labs.Chapter13;

/// <summary>The two checks of Section 13.3, from a run record and the cache folder.</summary>
public static class ResumeChecks
{
    /// <summary>
    /// Misses from every attempt minus the entries in the cache folder: at most the slot count (the calls in flight at
    /// the stop) when the folder started empty. A larger gap means completed calls were repeated.
    /// </summary>
    public static (long Misses, int Entries, long Gap, bool Passed) CacheGap(IndexRunRecord record, int entries, int slots)
    {
        long misses = record.Stages.Values.Sum(s => s.CacheMisses);
        long gap = misses - entries;
        return (misses, entries, gap, gap <= slots);
    }

    /// <summary>The misses one attempt added: the cumulative counts after it minus those before it.</summary>
    public static long MissesAdded(IReadOnlyDictionary<string, StageProgress> before, IReadOnlyDictionary<string, StageProgress> after) =>
        after.Sum(p => p.Value.CacheMisses - (before.TryGetValue(p.Key, out var b) ? b.CacheMisses : 0));
}

/// <summary>The index, update and changes commands.</summary>
public static class IndexLab
{
    private static readonly string[] StageOrder = ["parse", "chunk", "extract", "resolve", "load", "cluster", "report", "embed"];

    public static async Task<int> RunAsync(WebApplication app, StartIndexRun start, CancellationToken ct)
    {
        var services = app.Services;
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var embedding = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var extraction = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction");   // validates
        var indexing = services.GetRequiredService<IOptions<IndexingOptions>>().Value;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(extraction.Model, ct);
            try
            {
                EmbeddingDigestCheck.EnsureMatches(OllamaServer.Short(await server.GetDigestAsync(embedding.Model, ct)), embedding);
            }
            catch (InvalidOperationException ex)
            {
                throw new LabUsageException(ex.Message);
            }
        }

        var store = services.GetRequiredService<IndexRunStore>();
        var cache = services.GetRequiredService<FileDistributedCache>();
        var before = start.ResumeRunId is { } existing && await store.GetAsync(existing, ct) is { } earlier
            ? new Dictionary<string, StageProgress>(earlier.Stages) : [];

        await app.StartAsync(ct);                       // IndexWorker, the API, and Ctrl+C handling
        var stopping = app.Lifetime.ApplicationStopping;
        var result = await store.TryQueueAsync(start, ct);
        if (result.Request is not { } request)
        {
            Console.Error.WriteLine(result.MismatchedField is { } field
                ? $"Cannot resume: {field} differs from the run record."
                : "A run is already waiting.");
            await app.StopAsync(CancellationToken.None);
            return 2;
        }

        var url = app.Urls.FirstOrDefault() ?? "http://localhost:5313";
        Console.WriteLine($"{request.Mode} {request.RunId} on {request.CorpusPath}");
        Console.WriteLine($"Run record: GET {url}/api/index/runs/{request.RunId}   (Ctrl+C stops the run; resume it with --resume {request.RunId})");
        Console.WriteLine($"Cache: {Rel(cache.Root)} ({cache.EntryCount()} entries at the start) · stage outputs: {Rel(indexing.OutputsPath)} · " +
                          $"MaxDegreeOfParallelism {indexing.MaxDegreeOfParallelism}");

        IndexRunRecord? record = null;
        string lastLine = "";
        while (!stopping.IsCancellationRequested)
        {
            record = await store.GetAsync(request.RunId, CancellationToken.None);
            if (record is not null && Progress(record) is var line && line != lastLine)
            {
                Console.WriteLine(line);
                lastLine = line;
            }
            if (record is { Status: not (IndexRunStatus.Queued or IndexRunStatus.Running) }) break;
            try { await Task.Delay(TimeSpan.FromSeconds(2), stopping); } catch (OperationCanceledException) { }
        }

        await app.StopAsync(CancellationToken.None);    // on Ctrl+C the worker writes Interrupted before this returns
        record = await store.GetAsync(request.RunId, CancellationToken.None) ?? record;
        if (record is null) return 1;

        Print(record);
        var check = ResumeChecks.CacheGap(record, cache.EntryCount(), indexing.MaxDegreeOfParallelism);
        Console.WriteLine();
        Console.WriteLine($"Check 1 (needs an empty cache folder before the first attempt): misses from every attempt {check.Misses} " +
                          $"- cache entries {check.Entries} = {check.Gap}, " +
                          (check.Passed ? $"at most the {indexing.MaxDegreeOfParallelism} calls in flight at a stop."
                                        : $"more than the {indexing.MaxDegreeOfParallelism} slots: completed calls were repeated (or the folder wasn't empty)."));
        if (request.Mode == IndexRunMode.Replay)
        {
            var added = ResumeChecks.MissesAdded(before, record.Stages);
            Console.WriteLine($"Check 2 (replay): this attempt added {added} cache misses; expect 0.");
        }

        var capture = Path.Combine(LabPaths.CapturesDirectory, $"{record.RunId}.json");
        await File.WriteAllTextAsync(capture, JsonSerializer.Serialize(record, LabCorpus.Json), CancellationToken.None);
        Console.WriteLine($"Wrote {Rel(capture)}");
        return record.Status == IndexRunStatus.Completed ? 0 : 1;
    }

    private static string Progress(IndexRunRecord record)
    {
        var running = StageOrder.LastOrDefault(s => record.Stages.ContainsKey(s));
        if (running is null) return $"  {record.Status}";
        var p = record.Stages[running];
        return $"  {record.Status} · {running}: {p.Done + p.Skipped}/{p.Total} (skipped {p.Skipped}, quarantined {p.Quarantined}), " +
               $"cache hits {p.CacheHits}, misses {p.CacheMisses}";
    }

    public static void Print(IndexRunRecord record)
    {
        Console.WriteLine();
        Console.WriteLine($"{record.RunId} · {record.CorpusVersion}" + (record.PreviousRunId is { } p ? $" · update of {p}" : "") +
                          $" · {record.Status} · attempt {record.Attempts.Count}");
        var v = record.Versions;
        Console.WriteLine($"Setup: {v.ChatModel} (digest {v.ChatDigest}) · {v.EmbeddingModel} (digest {v.EmbeddingDigest}) · " +
                          $"Ollama {v.OllamaVersion} · {v.GraphStore}{(v.Gds is null ? "" : $" · GDS {v.Gds}")} · {v.Normalizer} · {v.Chunker} · " +
                          $"MaxDegreeOfParallelism {record.Settings.GetValueOrDefault("Atlas:Indexing:MaxDegreeOfParallelism")}");
        Console.WriteLine($"{"Stage",-8} {"Total",6} {"Done",6} {"Skipped",8} {"Quarant.",8} {"Hits",7} {"Misses",7} {"In tok",9} {"Out tok",9}");
        foreach (var stage in StageOrder.Where(record.Stages.ContainsKey))
        {
            var s = record.Stages[stage];
            Console.WriteLine($"{stage,-8} {s.Total,6} {s.Done,6} {s.Skipped,8} {s.Quarantined,8} {s.CacheHits,7} {s.CacheMisses,7} {s.InputTokens,9} {s.OutputTokens,9}");
        }
        Console.WriteLine("(Total, done, skipped and quarantined describe the last attempt; hits, misses and tokens add up every attempt.)");
        foreach (var a in record.Attempts)
            Console.WriteLine($"  attempt {a.Started:yyyy-MM-dd HH:mm:ss} to {a.Ended:HH:mm:ss}: {a.Status}{(a.Error is null ? "" : $" ({a.Error})")}");
    }

    // ---------------------------------------------------------------- changes

    public static async Task<int> ChangesAsync(IServiceProvider services, string runId, string documentId, CancellationToken ct)
    {
        var store = services.GetRequiredService<IndexRunStore>();
        var outputs = services.GetRequiredService<FileStageOutputStore>();
        var cache = services.GetRequiredService<FileDistributedCache>();
        var record = await store.GetAsync(runId, ct) ?? throw new LabUsageException($"{runId} has no run record under index/runs/.");
        var changes = await outputs.GetAsync<RunChanges>("changes", runId, ct)
                      ?? throw new LabUsageException($"{runId} recorded no changes (only an update does).");
        Print(record);

        Console.WriteLine();
        if (changes.Diff is { } diff)
            Console.WriteLine($"Diff against {record.PreviousRunId}: {diff.Added.Count} added, {diff.Changed.Count} changed " +
                              $"({diff.AclChanged.Count} ACL), {diff.Deleted.Count} deleted ({string.Join(", ", diff.Deleted)}), {diff.Unchanged} unchanged");
        if (changes.Graph is { } graph)
        {
            Console.WriteLine($"Entities added ({graph.AddedEntities.Count}): {Join(graph.AddedEntities)}");
            Console.WriteLine($"Entities re-summarized ({graph.ResummarizedEntities.Count}): {Join(graph.ResummarizedEntities)}");
            Console.WriteLine($"Entities removed ({graph.RemovedEntities.Count}): {Join(graph.RemovedEntities)}");
            Console.WriteLine($"Relationships changed: {graph.ChangedRelationships.Count}; dirty entities: {graph.DirtyEntities.Count}");
        }
        if (changes.Removed is { } removed)
            Console.WriteLine($"Orphans removed: {removed.OrphanedEntityIds.Count} entities, {removed.OrphanedRelationships.Count} relationships");
        Console.WriteLine("Communities, best-match Jaccard (weighted by members) per level, before->after / after->before:");
        foreach (var level in changes.Communities)
            Console.WriteLine($"  level {level.Level}: {level.CommunitiesA} -> {level.CommunitiesB} communities, {level.AToB:F3} / {level.BToA:F3}");
        if (changes.Reports is { } reports)
            Console.WriteLine($"Reports: {reports.Reused.Count} reused, {reports.Regenerated.Count} regenerated, {reports.Retired.Count} retired, " +
                              $"{reports.Quarantined.Count} quarantined");

        // ---- the --document check
        Console.WriteLine();
        Console.WriteLine($"References to {documentId}:");
        var erased = changes.Erased.FirstOrDefault(e => e.DocumentId == documentId)
                     ?? await outputs.GetAsync<ErasureRecord>("erasure", documentId, ct);
        var unitIds = erased?.TextUnitIds ?? [];
        var trace = await DocumentTrace.ReadAsync(services, documentId, unitIds, ct);
        var reportsCiting = (await new LabStore(services).ReadReportsAsync(null, ct))
            .Where(r => r.SourceDocumentIds.Contains(documentId)).Select(r => r.CommunityId).ToList();
        var outputsLeft = outputs.KeysWithPrefix("parse", documentId + "-").Count + outputs.KeysWithPrefix("chunk", documentId + "-").Count
                          + unitIds.Sum(u => outputs.KeysWithPrefix("extract", u + "-").Count);
        var scopesLeft = unitIds.Count(cache.HasScope);

        var checks = new (string What, int Left)[]
        {
            ("document node or row", trace.Documents),
            ("text units", trace.TextUnits),
            ($"entities mentioned by its {unitIds.Count} former units", trace.Entities),
            ("relationships whose provenance lists a former unit", trace.Relationships),
            ("community reports whose source list names it", reportsCiting.Count),
            ("stage outputs (parse, chunk, extract)", outputsLeft),
            ("scoped cache index files of its former units", scopesLeft),
        };
        foreach (var (what, left) in checks)
            Console.WriteLine($"  {(left == 0 ? "ok  " : "LEFT")} {what}: {left}");
        if (erased is null) Console.WriteLine($"  (no erasure record for {documentId}: the update didn't delete it, so its former units are unknown)");
        else Console.WriteLine($"  erased: {erased.TextUnitIds.Count} units, {erased.StageOutputs} stage outputs, {erased.CacheEntries} cache entries");
        if (reportsCiting.Count > 0) Console.WriteLine($"  reports still naming it: {Join(reportsCiting)}");
        Console.WriteLine("  Cached summary and report replies that restated the page stay on disk until the cache is pruned.");
        return checks.All(c => c.Left == 0) ? 0 : 1;
    }

    private static string Join(IReadOnlyList<string> ids) =>
        ids.Count == 0 ? "none" : string.Join(", ", ids.Take(25)) + (ids.Count > 25 ? $", ... ({ids.Count - 25} more)" : "");

    private static string Rel(string path) => Path.GetRelativePath(LabPaths.RepositoryRoot, path);
}

/// <summary>Read-only queries that find anything in the store still referring to a document or its former text units.</summary>
public static class DocumentTrace
{
    public sealed record Counts(int Documents, int TextUnits, int Entities, int Relationships);

    public const string Neo4jCypher = """
        OPTIONAL MATCH (d:Document {id: $documentId})
        WITH count(d) AS documents
        OPTIONAL MATCH (u:TextUnit) WHERE u.documentId = $documentId OR u.id IN $unitIds
        WITH documents, count(u) AS units
        OPTIONAL MATCH (:TextUnit {documentId: $documentId})-[:MENTIONS]->(e:Entity)
        WITH documents, units, count(DISTINCT e) AS entities
        OPTIONAL MATCH ()-[r:RELATED]->() WHERE any(id IN r.textUnitIds WHERE id IN $unitIds)
        RETURN documents, units, entities, count(r) AS relationships
        """;

    public const string PostgresSql = """
        SELECT (SELECT count(*) FROM documents WHERE id = @documentId)::int,
               (SELECT count(*) FROM text_units WHERE document_id = @documentId OR id = ANY (@unitIds))::int,
               (SELECT count(DISTINCT m.entity_id) FROM mentions m JOIN text_units u ON u.id = m.text_unit_id
                 WHERE u.document_id = @documentId)::int,
               (SELECT count(*) FROM relationships WHERE text_unit_ids && @unitIds)::int;
        """;

    public static async Task<Counts> ReadAsync(IServiceProvider services, string documentId, IReadOnlyList<string> unitIds, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        if (options.Provider == "Neo4j")
        {
            var result = await services.GetRequiredService<IDriver>().ExecutableQuery(Neo4jCypher)
                .WithParameters(new { documentId, unitIds = unitIds.ToArray() })
                .WithConfig(new QueryConfig(database: options.Neo4j.Database)).ExecuteAsync(ct);
            var r = result.Result[0];
            return new Counts(r["documents"].As<int>(), r["units"].As<int>(), r["entities"].As<int>(), r["relationships"].As<int>());
        }
        await using var cmd = services.GetRequiredService<NpgsqlDataSource>().CreateCommand(PostgresSql);
        cmd.Parameters.AddWithValue("documentId", documentId);
        cmd.Parameters.AddWithValue("unitIds", unitIds.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new Counts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }
}
