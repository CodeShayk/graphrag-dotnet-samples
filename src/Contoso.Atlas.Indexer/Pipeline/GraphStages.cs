using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// The resolve barrier: Chapter 8's resolver and graph builder over the extractions of every current text unit. One
/// output per run configuration, keyed by every extraction key, the alias file, thresholds, prompts and digests.
/// </summary>
public sealed class ResolveStage(EntityResolver resolver, GraphBuilder builder, IStageOutputStore outputs,
    IOptions<ResolutionOptions> options) : IIndexStage
{
    public string Name => "resolve";

    public string Version => "resolution-tiers@v1";

    public async Task RunAsync(IndexRunContext run, CancellationToken ct) => run.Graph = await ResolveAsync(run, ct);

    public async Task<ResolvedGraph> ResolveAsync(IndexRunContext run, CancellationToken ct)
    {
        var documents = run.Documents.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var keys = new List<string>();
        var units = new List<ExtractedUnit>();
        foreach (var unit in run.Units)
        {
            var key = StageKeys.Extraction(unit, run.Versions);
            keys.Add(key);
            var extraction = await outputs.GetAsync<UnitExtraction>("extract", key, ct)
                ?? throw new InvalidOperationException($"Text unit {unit.Id} has no extraction output; the extract stage didn't finish.");
            if (!extraction.IsQuarantined) units.Add(ToExtractedUnit(unit, documents[unit.DocumentId], extraction));
        }

        run.UnitFlags = units.Where(u => u.Flags.Count > 0).ToDictionary(u => u.UnitId, u => u.Flags, StringComparer.Ordinal);

        var aliasPath = Path.Combine(run.CorpusPath, CorpusParser.AliasFile);
        var aliasHash = File.Exists(aliasPath) ? StageKeys.Sha256(await File.ReadAllBytesAsync(aliasPath, ct)) : "none";
        var resolveKey = StageKeys.Resolve(keys, aliasHash, run.Versions);
        run.Keys[Name] = resolveKey;
        run.Progress.SetTotal(Name, 1);
        if (await outputs.HasAsync(Name, resolveKey, ct) && await outputs.GetAsync<ResolvedGraph>(Name, resolveKey, ct) is { } stored)
        {
            run.Progress.Skipped(Name);
            return stored;
        }

        var aliases = File.Exists(aliasPath) ? AliasTable.Load(aliasPath) : new AliasTable([]);
        var o = options.Value;
        var resolution = await resolver.ResolveAsync(units, aliases, new MergeLog(TimeProvider.System, []),
            new ResolutionThresholds(o.High, o.Low), o, ct);
        var graph = await builder.BuildAsync(units, resolution.Mentions, aliases, ct);
        await outputs.PutAsync(Name, resolveKey, graph, ct);
        run.Progress.Completed(Name);
        return graph;
    }

    /// <summary>A unit's extraction as resolution reads it: provenance, claims with the document date, Chapter 7's flags.</summary>
    public static ExtractedUnit ToExtractedUnit(TextUnit unit, Document document, UnitExtraction extraction) =>
        new(unit.Id, unit.DocumentId, unit.ChunkIndex, unit.OverlapTokens, unit.AclGroup, document.SourceDate, unit.Text,
            extraction.Result, [.. extraction.Claims.Select(c => new ClaimRecord(unit.Id, unit.DocumentId, document.SourceDate, c))],
            [.. InjectionHeuristics.Flags(unit, extraction.Result, HasHiddenText(document))]);

    public static bool HasHiddenText(Document document) => document.Sections.SelectMany(s => s.Blocks).Any(b => b.Hidden);
}

/// <summary>
/// Chapter 9's idempotent upserts: documents, text units, entities, mentions and relationships, in that order. The
/// store counts a batch only after its managed transaction returns, so a retried batch is never counted twice.
/// </summary>
public sealed class LoadStage(IGraphStore store, IndexRunContextAccessor current) : IIndexStage
{
    public string Name => "load";

    public string Version => "idempotent-upserts@v1";

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        var graph = run.Graph ?? throw new InvalidOperationException("The resolve stage produced no graph.");
        var storage = ToStorage(run, graph);
        await store.EnsureSchemaAsync(ct);
        run.Progress.SetTotal(Name, run.Documents.Count + run.Units.Count + storage.Entities.Count
                                    + storage.Mentions.Count + storage.Relationships.Count);
        await store.UpsertDocumentsAsync(run.Documents, ct);
        run.Progress.Completed(Name, run.Documents.Count);
        await store.UpsertTextUnitsAsync(run.Units, ct);
        run.Progress.Completed(Name, run.Units.Count);
        await store.UpsertEntitiesAsync(storage.Entities, ct);
        run.Progress.Completed(Name, storage.Entities.Count);
        await store.UpsertMentionsAsync(storage.Mentions, ct);
        run.Progress.Completed(Name, storage.Mentions.Count);
        await store.UpsertRelationshipsAsync(storage.Relationships, ct);
        run.Progress.Completed(Name, storage.Relationships.Count);
    }

    /// <summary>
    /// Step 4 of an update (Listing 13.9): the touched documents and their units, the entities the change made dirty
    /// (new descriptions and degrees overwrite), the touched units' mentions, and every relationship with a dirty
    /// endpoint (assigned weights overwrite).
    /// </summary>
    public async Task LoadAsync(IReadOnlyList<Document> touched, ResolvedGraph after, GraphChanges changes, CancellationToken ct)
    {
        var run = current.Current ?? throw new InvalidOperationException("No index run is in progress.");
        var touchedIds = touched.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var units = run.Units.Where(u => touchedIds.Contains(u.DocumentId)).ToList();
        var unitIds = units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var dirty = changes.DirtyEntities.ToHashSet(StringComparer.Ordinal);
        var storage = ToStorage(run, after);

        var entities = storage.Entities.Where(e => dirty.Contains(e.Id)).ToList();
        var mentions = storage.Mentions.Where(m => unitIds.Contains(m.TextUnitId)).ToList();
        var relationships = storage.Relationships
            .Where(r => dirty.Contains(r.SourceId) || dirty.Contains(r.TargetId) || r.TextUnitIds.Any(unitIds.Contains)).ToList();
        run.Progress.Begin(Name, touched.Count + units.Count + entities.Count + mentions.Count + relationships.Count);
        await store.EnsureSchemaAsync(ct);
        await store.UpsertDocumentsAsync(touched, ct);
        await store.UpsertTextUnitsAsync(units, ct);
        // Endpoints first: a relationship to a new entity needs that entity, and mentions need both ends.
        await store.UpsertEntitiesAsync(entities, ct);
        await store.UpsertMentionsAsync(mentions, ct);
        await store.UpsertRelationshipsAsync(relationships, ct);
        run.Progress.Completed(Name, touched.Count + units.Count + entities.Count + mentions.Count + relationships.Count);
        run.Progress.End(Name);
    }

    /// <summary>The resolved graph in storage records, with each entity's Chapter 7 flags from its units.</summary>
    public static StorageGraph ToStorage(IndexRunContext run, ResolvedGraph graph) =>
        ResolvedGraphMapping.ToStorage(graph, run.Units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal), run.UnitFlags);
}

/// <summary>
/// Chapter 11's hierarchy over the loaded graph. The output (the community list) is keyed by the relationships and
/// weights, Leiden settings, hub lists and detector; the store is always replaced with it, which is cheap. On an
/// update the membership diff against the previous run is recorded in both directions (Listing 11.6).
/// </summary>
public sealed class ClusterStage(HierarchyBuilder hierarchy, IGraphStore store, IStageOutputStore outputs,
    IOptions<ClusteringOptions> clustering, ICommunityDetector detector) : IIndexStage
{
    public string Name => "cluster";

    public string Version => detector.GetType().Name;

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        var graph = run.Graph ?? throw new InvalidOperationException("The resolve stage produced no graph.");
        var key = StageKeys.Cluster(graph.Relationships.Select(r => ResolvedGraphMapping.ToStorage(r)), run.Versions, Version);
        run.Keys[Name] = key;
        run.Progress.SetTotal(Name, 1);

        IReadOnlyList<GraphCommunity> communities;
        if (await outputs.HasAsync(Name, key, ct) && await outputs.GetAsync<List<GraphCommunity>>(Name, key, ct) is { } stored)
        {
            communities = stored;
            run.Progress.Skipped(Name);
        }
        else
        {
            communities = await hierarchy.BuildAsync(clustering.Value.ToSettings(), ct);
            await outputs.PutAsync(Name, key, communities, ct);
            run.Progress.Completed(Name);
        }
        await store.ReplaceCommunitiesAsync(communities, ct);
        run.Communities = communities;

        if (run.Previous.ClusterKey != ""
            && await outputs.GetAsync<List<GraphCommunity>>(Name, run.Previous.ClusterKey, ct) is { } before)
            run.Changes.Communities = [.. MembershipDiff.ByLevel(before, communities)];
    }
}

/// <summary>
/// Reports by membership (Listing 13.12): reuse a stored report on an exact match of membership, level and prompt
/// version with no dirty member and no regenerated child, regenerate the rest finest level first, and retire stored
/// reports whose community no longer exists (the sweep deletes a report no community holds).
/// </summary>
public sealed class ReportStage(ReportGenerator generator, ReportPrompt prompt, ReportRunLog runLog, IGraphStore store,
    IStageOutputStore outputs, IOptions<IndexingOptions> indexing, GpuSchedule? schedule = null) : IIndexStage
{
    public string Name => "report";

    public string Version => prompt.Version;

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        // This run's own reports first (a resume), else the previous run's (an update), else none (a new run).
        var stored = await outputs.GetAsync<List<CommunityReport>>(Name, run.RunId, ct)
                     ?? (run.Previous.RunId is { } previous ? await outputs.GetAsync<List<CommunityReport>>(Name, previous, ct) : null)
                     ?? [];
        var dirty = (run.Changes.Graph?.DirtyEntities ?? []).ToHashSet(StringComparer.Ordinal);
        var plan = ReportPlanner.Plan(run.Communities, stored, dirty, prompt.Version);
        run.Progress.SetTotal(Name, run.Communities.Count);
        run.Progress.Skipped(Name, plan.Reuse.Count);

        await store.UpsertCommunityReportsAsync(plan.Reuse, ct);   // stored under the new ids
        var o = indexing.Value;
        int budget = ReportBudget.ContextBudget(ReportBudget.LoadedContext, ReportBudget.OutputReserve, o.TokenizerRatio, o.ReportTemplateTokens);
        int quarantinedBefore = runLog.Quarantined.Count;
        if (schedule is not null) await schedule.WaitForGpuAsync(ct);              // Chapter 19: before the first report call
        var generated = await generator.GenerateAsync(run.Communities,
            plan.Regenerate.Select(c => c.Id).ToHashSet(StringComparer.Ordinal),
            plan.Reuse.ToDictionary(r => r.CommunityId, StringComparer.Ordinal), budget,
            async (written, token) =>
            {
                await outputs.PutAsync(Name, run.RunId, (List<CommunityReport>)[.. plan.Reuse, .. written], token);
                if (schedule is not null) await schedule.WaitForGpuAsync(token);   // and before each next one
            },
            ct);
        run.Progress.Completed(Name, generated.Count);
        run.Progress.Quarantined(Name, runLog.Quarantined.Count - quarantinedBefore);

        List<CommunityReport> all = [.. plan.Reuse, .. generated];
        await outputs.PutAsync(Name, run.RunId, all, ct);
        await store.SweepOrphansAsync(ct);                          // retires plan.RetireIds
        run.Reports = all;
        run.Changes.Reports = new ReportChanges(
            [.. plan.Reuse.Select(r => r.CommunityId)], [.. plan.Regenerate.Select(c => c.Id)], plan.RetireIds,
            [.. runLog.Quarantined.Skip(quarantinedBefore)]);
    }
}

/// <summary>
/// Chapter 10's rule for entities, text units and reports: embed only rows whose stored input hash and embedding space
/// don't already match, in batches of 32.
/// </summary>
public sealed class EmbedStage(IVectorIndex index, EmbeddingInputs inputs, EmbeddingBatcher batcher, IOptions<EmbeddingOptions> options,
    GpuSchedule? schedule = null) : IIndexStage
{
    public string Name => "embed";

    public string Version => options.Value.Space.ToString();

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        var graph = run.Graph ?? throw new InvalidOperationException("The resolve stage produced no graph.");
        var space = options.Value.Space;
        await index.EnsureIndexesAsync(ct);

        var aliases = graph.Entities.ToDictionary(e => e.Id, e => (IReadOnlyList<string>)[.. e.Names
            .Where(n => !string.Equals(n, e.Name, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)], StringComparer.Ordinal);
        var storage = LoadStage.ToStorage(run, graph);
        var work = new List<(VectorTarget Target, string Id, Func<string> Input)>();
        work.AddRange(storage.Entities.Select(e => (VectorTarget.Entities, e.Id, (Func<string>)(() => inputs.ForEntity(e, aliases[e.Id])))));
        work.AddRange(run.Units.Select(u => (VectorTarget.TextUnits, u.Id, (Func<string>)(() => inputs.ForTextUnit(u)))));
        work.AddRange(run.Reports.Select(r => (VectorTarget.CommunityReports, r.CommunityId, (Func<string>)(() => inputs.ForReport(r)))));
        // Chapter 20: a mixed entity's scoped description gets its own vector in the scoped index.
        work.AddRange(storage.Entities.Where(e => e.ScopedDescription is not null).Select(e => (VectorTarget.ScopedEntities, e.Id,
            (Func<string>)(() => inputs.ForEntity(e with { Description = e.ScopedDescription! }, aliases[e.Id])))));
        run.Progress.SetTotal(Name, work.Count);

        foreach (var target in work.GroupBy(w => w.Target))
        {
            var stored = await index.GetInputHashesAsync(target.Key, space, ct);
            var pending = new List<(string Id, string Input)>();
            foreach (var (_, id, input) in target)
            {
                string text;
                try { text = input(); }
                catch (InvalidOperationException) { run.Progress.Quarantined(Name); continue; }   // over the input cap
                if (stored.GetValueOrDefault(id) == EmbeddingInputs.Hash(text)) run.Progress.Skipped(Name);
                else pending.Add((id, text));
            }
            if (pending.Count == 0) continue;
            if (schedule is not null) await schedule.WaitForGpuAsync(ct);      // Chapter 19
            var vectors = await batcher.EmbedAsync([.. pending.Select(p => p.Input)], ct);
            await index.UpsertAsync(target.Key,
                [.. pending.Select((p, i) => new VectorRecord(p.Id, vectors[i], space.ToString(), EmbeddingInputs.Hash(p.Input)))], ct);
            run.Progress.Completed(Name, pending.Count);
        }
    }
}

/// <summary>The run being executed, for code that the incremental update calls without a run parameter.</summary>
public sealed class IndexRunContextAccessor
{
    private static readonly AsyncLocal<IndexRunContext?> Value = new();

    public IndexRunContext? Current
    {
        get => Value.Value;
        set => Value.Value = value;
    }
}
