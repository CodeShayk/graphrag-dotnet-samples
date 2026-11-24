using Contoso.Atlas.Core.Communities;
using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

public sealed record QuarantineEntry(string TextUnitId, string DocumentId, string Reason);

/// <summary>One line of index/quarantine-list.jsonl: ids, never text, and the run that flagged the unit.</summary>
public sealed record QuarantineListEntry(string TextUnitId, string DocumentId, string Reason, string RunId);

/// <summary>
/// Chapter 20: the withdrawal that outlasts the run. Step 0 of Listing 20.1 appends each quarantined unit to
/// index/quarantine-list.jsonl (beside Atlas:Indexing:RunsPath), and the chunk stage of every later run drops listed
/// units. The list holds ids, never text, so it adds no copy to Figure 20.1's map.
/// </summary>
public sealed class QuarantineList(IOptions<IndexingOptions> options)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Path => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(options.Value.RunsPath)))!,
        "quarantine-list.jsonl");

    public async Task AppendAsync(string runId, IReadOnlyList<QuarantineEntry> entries, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var known = (await ReadUnlockedAsync(ct)).Select(e => e.TextUnitId).ToHashSet(StringComparer.Ordinal);
            var lines = entries.Where(e => !known.Contains(e.TextUnitId))
                .Select(e => JsonSerializer.Serialize(new QuarantineListEntry(e.TextUnitId, e.DocumentId, e.Reason, runId), FileStageOutputStore.Json) + "\n");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            await File.AppendAllTextAsync(Path, string.Concat(lines), ct);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<QuarantineListEntry>> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await ReadUnlockedAsync(ct); }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlySet<string>> UnitIdsAsync(CancellationToken ct) =>
        (await ReadAsync(ct)).Select(e => e.TextUnitId).ToHashSet(StringComparer.Ordinal);

    private async Task<IReadOnlyList<QuarantineListEntry>> ReadUnlockedAsync(CancellationToken ct) =>
        File.Exists(Path)
            ? [.. (await File.ReadAllLinesAsync(Path, ct)).Where(l => l.Length > 0)
                .Select(l => JsonSerializer.Deserialize<QuarantineListEntry>(l, FileStageOutputStore.Json)!)]
            : [];
}

/// <summary>
/// Chapter 20: Chapter 13's eviction through the cache's scope index, by document ids (EvictAsync, the erasure
/// cascade) or by text-unit ids (EvictUnitsAsync, quarantine): the extraction outputs and the scoped cache entries
/// whose replies read the units, because those replies still contain what the units said.
/// </summary>
public sealed class CacheErasure(ErasureCascade cascade)
{
    public Task EvictAsync(IReadOnlyList<string> documentIds, CancellationToken ct) => cascade.EvictAsync(documentIds, ct);

    /// <summary>
    /// Returns the stage outputs and cache entries removed. With the graph and communities the units fed, the summary
    /// and report scopes above them are evicted too (the cascade's DerivedScopes).
    /// </summary>
    public async Task<(int Outputs, int Entries)> EvictUnitsAsync(IReadOnlyList<string> unitIds, CancellationToken ct,
        ResolvedGraph? graph = null, IReadOnlyList<GraphCommunity>? communities = null)
    {
        var (removed, entries, _) = await cascade.EvictUnitsAsync(unitIds, graph, communities, ct);
        return (removed, entries);
    }
}

/// <summary>Chapter 20: the cluster, report and embed stages as one step, for what a quarantine re-derives.</summary>
public sealed class IndexStages(ClusterStage cluster, ReportStage report, EmbedStage embed)
{
    public async Task ClusterAndReportAsync(IndexRunContext run, GraphChanges changes, CancellationToken ct)
    {
        run.Changes.Graph = changes;                                 // the report stage regenerates dirty chains from it
        foreach (var stage in new IIndexStage[] { cluster, report, embed })
            await StageRunner.RunAsync(stage, run, ct);
    }
}

/// <summary>
/// Listing 20.1: quarantine as withdrawal plus re-derivation, reusing Chapter 13's incremental machinery. Every text
/// unit whose extraction carries unit:instruction-like is withdrawn; descriptions it fed are re-summarized and every
/// report chain above it regenerated, so the claim doesn't survive in a summary. The run record lists the units, and
/// the review gate holds the run until someone has reviewed that list.
/// </summary>
public sealed class QuarantineStep(IGraphStore store, IStageOutputStore outputs,
    QuarantineList quarantine, CacheErasure erasure, ResolveStage resolver,
    LoadStage loader, IndexStages stages, ILogger<QuarantineStep> logger)
{
    public const string Flag = "unit:instruction-like";

    /// <summary>The units of this run whose stored extraction Chapter 7's heuristics flag as instruction-like.</summary>
    public async Task<IReadOnlyList<QuarantineEntry>> FindAsync(IndexRunContext run, CancellationToken ct)
    {
        var entries = new List<QuarantineEntry>();
        foreach (var unit in run.Units)
        {
            var extraction = await outputs.GetAsync<UnitExtraction>("extract", StageKeys.Extraction(unit, run.Versions), ct);
            if (extraction is null || extraction.IsQuarantined) continue;
            if (InjectionHeuristics.Flags(unit, extraction.Result, false).Contains(Flag))
                entries.Add(new QuarantineEntry(unit.Id, unit.DocumentId, Flag));
        }
        return entries;
    }

    public async Task ApplyAsync(IndexRunContext run,
        IReadOnlyList<QuarantineEntry> entries, CancellationToken ct)
    {
        string[] unitIds = [.. entries.Select(e => e.TextUnitId)];
        logger.LogWarning("index.quarantine {RunId}: {Units}", run.RunId, string.Join(", ", entries.Select(e => $"{e.TextUnitId} ({e.DocumentId})")));

        // 0. Persist the list every later run reads.
        await quarantine.AppendAsync(run.RunId, entries, ct);

        // 1. Remove units, vectors and MENTIONS; strip ids from RELATED provenance.
        DeletionResult withdrawn = await store.DeleteTextUnitsAsync(unitIds, ct);

        // 2. Evict stage outputs and cached replies that read these units (Chapter 13's scopes), and the summary and
        //    report replies above them.
        ResolvedGraph before = await outputs.GetAsync<ResolvedGraph>("resolve", run.ResolveKey, ct)
            ?? throw new InvalidOperationException("This run has no resolve output.");
        var communities = run.Keys.TryGetValue("cluster", out var clusterKey)
            ? await outputs.GetAsync<List<GraphCommunity>>("cluster", clusterKey, ct) : null;
        await erasure.EvictUnitsAsync(unitIds, ct, before, communities);

        // 3. Re-resolve as Listing 13.9 does: dirty descriptions are re-summarized,
        //    and re-embedded when the input hash changes.
        run.Units = [.. run.Units.Where(u => !unitIds.Contains(u.Id))];   // the withdrawn units feed nothing now
        ResolvedGraph after = await resolver.ResolveAsync(run, ct);
        run.Graph = after;
        GraphChanges changes = GraphChanges.Between(before, after);
        await loader.LoadAsync([], after, changes, ct);

        // 4. Prune orphans only after the load, then re-cluster and regenerate
        //    dirty report chains (Listing 13.12), re-embedding the new reports.
        await store.RemoveOrphansAsync(withdrawn, ct);
        await stages.ClusterAndReportAsync(run, changes, ct);
    }
}
