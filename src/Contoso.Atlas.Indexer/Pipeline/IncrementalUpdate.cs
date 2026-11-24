using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>Section 13.5's five steps, run between the parse stage (and its diff) and the cluster stage of an update.</summary>
public sealed class IncrementalUpdate(IStageOutputStore outputs, IGraphStore store, ErasureCascade erasure,
    StageRunner stages, ResolveStage resolver, LoadStage loader)
{
    public async Task ApplyAsync(CorpusDiff diff, IndexRunContext run, CancellationToken ct)
    {
        // 1. Remove what deleted and changed documents contributed; persist the orphan candidates.
        OrphanCandidates candidates =
            await outputs.GetAsync<OrphanCandidates>("update", run.RunId, ct) ?? new();
        foreach (string documentId in diff.Deleted.Concat(diff.Changed.Select(d => d.Id)))
        {
            candidates.Add(await store.DeleteDocumentAsync(documentId, ct));
            await outputs.PutAsync("update", run.RunId, candidates, ct);   // survives a crashed update
        }
        await erasure.EvictAsync(diff.Deleted, ct);   // stage outputs and scoped cache entries

        // 2. Chunk and extract only added and changed documents; unchanged text hits the cache.
        IReadOnlyList<Document> touched = [.. diff.Added, .. diff.Changed];
        await stages.ChunkAndExtractAsync(touched, run, ct);

        // 3. Resolve from the extractions of every current text unit; compare with the previous graph.
        ResolvedGraph before = await outputs.GetAsync<ResolvedGraph>("resolve", run.Previous.ResolveKey, ct)
            ?? throw new InvalidOperationException("The previous run has no resolve output.");
        ResolvedGraph after = await resolver.ResolveAsync(run, ct);
        GraphChanges changes = GraphChanges.Between(before, after);
        changes = changes.WithDirtyEntities(after.EntityIdsMentionedBy(diff.AclChanged)); // new access groups

        // 4. Load what changed: assigned weights and new descriptions overwrite.
        await loader.LoadAsync(touched, after, changes, ct);

        // 5. Remove candidates the new graph no longer supports, then sweep for any left over.
        await store.RemoveOrphansAsync(candidates.NotIn(after), ct);
        await store.SweepOrphansAsync(ct);
        run.Changes.Record(changes, candidates.NotIn(after));
    }
}

/// <summary>
/// What DeleteDocumentAsync left with empty provenance, across every document an update deletes or replaces. Only
/// candidates: the new version of a changed document may mention the same entities again.
/// </summary>
public sealed class OrphanCandidates
{
    public List<string> Documents { get; init; } = [];
    public List<string> EntityIds { get; init; } = [];
    public List<RelationshipKey> Relationships { get; init; } = [];

    public void Add(DeletionResult result)
    {
        if (!Documents.Contains(result.DocumentId)) Documents.Add(result.DocumentId);
        foreach (var id in result.OrphanedEntityIds.Where(id => !EntityIds.Contains(id))) EntityIds.Add(id);
        foreach (var key in result.OrphanedRelationships.Where(k => !Relationships.Contains(k))) Relationships.Add(key);
    }

    /// <summary>The candidates the new graph doesn't contain, as the store's deletion contract.</summary>
    public DeletionResult NotIn(ResolvedGraph graph)
    {
        var entities = graph.Entities.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var relationships = graph.Relationships.Select(r => new RelationshipKey(r.SourceId, r.TargetId, r.Kind)).ToHashSet();
        return new DeletionResult(string.Join(",", Documents), [],
            [.. EntityIds.Where(id => !entities.Contains(id)).Order(StringComparer.Ordinal)],
            [.. Relationships.Where(k => !relationships.Contains(k))
                .OrderBy(k => k.SourceId, StringComparer.Ordinal).ThenBy(k => k.TargetId, StringComparer.Ordinal)
                .ThenBy(k => k.Kind, StringComparer.Ordinal)]);
    }
}

/// <summary>
/// How the resolved graph changed between two runs. Dirty entities are those whose description, mentions or
/// relationships changed (both endpoints of a changed relationship), plus any added by <see cref="WithDirtyEntities"/>;
/// they decide which reports Section 13.6 regenerates.
/// </summary>
public sealed record GraphChanges(
    IReadOnlyList<string> AddedEntities, IReadOnlyList<string> RemovedEntities, IReadOnlyList<string> ResummarizedEntities,
    IReadOnlyList<string> ChangedRelationships, IReadOnlyList<string> DirtyEntities)
{
    public static GraphChanges Between(ResolvedGraph before, ResolvedGraph after)
    {
        var old = before.Entities.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var now = after.Entities.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var added = now.Keys.Where(id => !old.ContainsKey(id)).Order(StringComparer.Ordinal).ToList();
        var removed = old.Keys.Where(id => !now.ContainsKey(id)).Order(StringComparer.Ordinal).ToList();
        var resummarized = now.Values.Where(e => old.TryGetValue(e.Id, out var o) && o.Description != e.Description)
            .Select(e => e.Id).Order(StringComparer.Ordinal).ToList();
        var mentionsMoved = now.Values.Where(e => old.TryGetValue(e.Id, out var o) && !o.TextUnitIds.SequenceEqual(e.TextUnitIds))
            .Select(e => e.Id);

        static string Key(Core.Resolution.GraphRelationship r) => $"{r.SourceId}|{r.TargetId}|{r.Kind}";
        var oldRels = before.Relationships.ToDictionary(Key, StringComparer.Ordinal);
        var newRels = after.Relationships.ToDictionary(Key, StringComparer.Ordinal);
        var changedRels = newRels.Where(p => !oldRels.TryGetValue(p.Key, out var o) || o.Weight != p.Value.Weight
                                             || o.Description != p.Value.Description || !o.TextUnitIds.SequenceEqual(p.Value.TextUnitIds)
                                             || o.ValidFrom != p.Value.ValidFrom || o.ValidTo != p.Value.ValidTo)
            .Select(p => p.Value)
            .Concat(oldRels.Where(p => !newRels.ContainsKey(p.Key)).Select(p => p.Value))
            .ToList();

        var dirty = added.Concat(removed).Concat(resummarized).Concat(mentionsMoved)
            .Concat(changedRels.SelectMany(r => new[] { r.SourceId, r.TargetId }))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new GraphChanges(added, removed, resummarized,
            [.. changedRels.Select(Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], dirty);
    }

    public GraphChanges WithDirtyEntities(IEnumerable<string> entityIds) =>
        this with { DirtyEntities = [.. DirtyEntities.Concat(entityIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] };
}

public static class ResolvedGraphExtensions
{
    /// <summary>The entities mentioned by any text unit of the given documents (an ACL change marks them dirty).</summary>
    public static IReadOnlyList<string> EntityIdsMentionedBy(this ResolvedGraph graph, IEnumerable<string> documentIds)
    {
        var documents = documentIds.ToHashSet(StringComparer.Ordinal);
        return [.. graph.Entities.Where(e => e.DocumentIds.Any(documents.Contains)).Select(e => e.Id).Order(StringComparer.Ordinal)];
    }
}

/// <summary>The reports a run reused, regenerated, retired and quarantined.</summary>
public sealed record ReportChanges(IReadOnlyList<string> Reused, IReadOnlyList<string> Regenerated,
    IReadOnlyList<string> Retired, IReadOnlyList<string> Quarantined);

/// <summary>What erasing one deleted document removed: its units, stage outputs and scoped cache entries.</summary>
public sealed record ErasureRecord(string DocumentId, IReadOnlyList<string> TextUnitIds, int StageOutputs, int CacheEntries);

/// <summary>
/// An update's account of itself, saved as the "changes" output under the run id: the corpus diff, the graph changes,
/// what the orphan removal deleted, the membership agreement per level, the report plan and every erasure.
/// </summary>
public sealed class RunChanges
{
    public CorpusDiffSummary? Diff { get; set; }
    public GraphChanges? Graph { get; set; }
    public DeletionResult? Removed { get; set; }
    public List<LevelAgreement> Communities { get; set; } = [];
    public ReportChanges? Reports { get; set; }
    public List<ErasureRecord> Erased { get; set; } = [];

    public void Record(GraphChanges changes, DeletionResult removed)
    {
        Graph = changes;
        Removed = removed;
    }
}

/// <summary>The diff in ids and counts, as the run's changes record keeps it.</summary>
public sealed record CorpusDiffSummary(IReadOnlyList<string> Added, IReadOnlyList<string> Changed,
    IReadOnlyList<string> AclChanged, IReadOnlyList<string> Deleted, int Unchanged)
{
    public static CorpusDiffSummary Of(CorpusDiff diff) =>
        new([.. diff.Added.Select(d => d.Id)], [.. diff.Changed.Select(d => d.Id)], diff.AclChanged, diff.Deleted, diff.Unchanged);
}

/// <summary>
/// Removes everything a deleted document produced outside the graph store: its parse and chunk outputs, the extraction
/// outputs of its text units, and the response-cache entries recorded under those unit ids (Section 13.3's scopes).
/// Cached summary and report replies that restated the document stay until the cache is pruned.
/// </summary>
public sealed class ErasureCascade(FileStageOutputStore outputs, FileDistributedCache cache, IndexRunContextAccessor current)
{
    public async Task EvictAsync(IReadOnlyList<string> documentIds, CancellationToken ct)
    {
        foreach (var documentId in documentIds)
        {
            var unitIds = new SortedSet<string>(StringComparer.Ordinal);
            int removed = 0, entries = 0;
            foreach (var key in outputs.KeysWithPrefix("chunk", documentId + "-"))
            {
                foreach (var unit in await outputs.GetAsync<List<Core.Chunking.TextUnit>>("chunk", key, ct) ?? [])
                    unitIds.Add(unit.Id);
                await outputs.RemoveAsync("chunk", key, ct);
                removed++;
            }
            foreach (var key in outputs.KeysWithPrefix("parse", documentId + "-"))
            {
                await outputs.RemoveAsync("parse", key, ct);
                removed++;
            }
            foreach (var unitId in unitIds)
            {
                foreach (var key in outputs.KeysWithPrefix("extract", unitId + "-"))
                {
                    await outputs.RemoveAsync("extract", key, ct);
                    removed++;
                }
                entries += cache.EvictScope(unitId);
            }
            var record = new ErasureRecord(documentId, [.. unitIds], removed, entries);
            await outputs.PutAsync("erasure", documentId, record, ct);
            if (current.Current is { } run && run.Changes.Erased.All(e => e.DocumentId != documentId))
                run.Changes.Erased.Add(record);
        }
    }
}

/// <summary>Runs one stage with its progress bracketed and the run record flushed at the boundary.</summary>
public sealed class StageRunner(ChunkStage chunk, ExtractStage extract)
{
    public static async Task RunAsync(IIndexStage stage, IndexRunContext run, CancellationToken ct)
    {
        run.Progress.Begin(stage.Name);
        await run.FlushAsync(ct);
        try
        {
            await stage.RunAsync(run, ct);
        }
        finally
        {
            run.Progress.End(stage.Name);
        }
        await run.FlushAsync(ct);
    }

    /// <summary>
    /// Step 2 of an update: chunk and extract. Every current document goes through both stages, and the documents the
    /// diff didn't touch find their outputs under unchanged keys and are skipped, so only <paramref name="touched"/>
    /// costs work.
    /// </summary>
    public async Task ChunkAndExtractAsync(IReadOnlyList<Document> touched, IndexRunContext run, CancellationToken ct)
    {
        var current = run.Documents.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        if (touched.FirstOrDefault(d => !current.Contains(d.Id)) is { } stray)
            throw new InvalidOperationException($"{stray.Id} was touched by the diff but isn't among the run's documents.");
        await RunAsync(chunk, run, ct);
        await RunAsync(extract, run, ct);
    }
}
