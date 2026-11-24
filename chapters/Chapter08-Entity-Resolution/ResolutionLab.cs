using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter08;

/// <summary>The resolve, merge-log and show commands.</summary>
public static class ResolutionLab
{
    public const string MergeLogFile = "merge-log.jsonl";
    public const string ReviewFile = "review.jsonl";
    public const string PairsFile = "pairs.jsonl";
    public const string GraphFile = "graph.json";
    public const string ReportFile = "resolution-report.json";
    public const string PairLabels = "tests/Contoso.Atlas.Tests/Labels/resolution-pairs.json";

    /// <summary>Chapter 7's per-unit records as resolution input (quarantined units never reach the graph).</summary>
    public static IReadOnlyList<ExtractedUnit> ToUnits(IEnumerable<UnitRecord> records) =>
        [.. records.Where(r => r.Failure is null).Select(r => new ExtractedUnit(r.UnitId, r.DocumentId, r.ChunkIndex, r.OverlapTokens,
            r.AclGroup, r.SourceDate, r.Text, r.Result, r.Claims, r.Flags))];

    public static IReadOnlyList<LabelledPair> LoadPairs(string path) =>
        JsonSerializer.Deserialize<List<LabelledPair>>(File.ReadAllText(path), LabCorpus.Json) ?? [];

    /// <summary>Every merge-log entry that touches the entity or anything merged into it, in log order.</summary>
    public static IReadOnlyList<MergeLogEntry> History(IReadOnlyList<MergeLogEntry> entries, string entityId)
    {
        var group = new HashSet<string>(StringComparer.Ordinal) { entityId };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var e in entries.Where(e => e.Kind == MergeLogKind.Merge && group.Contains(e.SurvivorId)))
                grew |= group.Add(e.AbsorbedId);
        }
        return [.. entries.Where(e => group.Contains(e.SurvivorId) || group.Contains(e.AbsorbedId))];
    }

    // ---------------------------------------------------------------- resolve

    public static async Task<int> ResolveAsync(IServiceProvider services, bool report, CancellationToken ct)
    {
        var settings = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction");   // validates
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var options = services.GetRequiredService<IOptions<ResolutionOptions>>().Value;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(settings.Model, ct);
            await server.EnsureModelInstalledAsync(atlas.Models.Embedding, ct);
        }

        var capture = Path.Combine(LabPaths.ChapterCaptures(ExtractionCapture.Chapter07Folder), ExtractionCapture.FullRunFile);
        var (extractionSetup, records) = await ExtractionCapture.ReadAsync(capture, ct);
        var units = ToUnits(records);
        var aliases = AliasTable.Load(Path.Combine(LabPaths.Corpus(null), "aliases.json"));

        // A rerun keeps earlier "different" verdicts and undone merges, so it never asks about those pairs again.
        var logPath = Path.Combine(LabPaths.CapturesDirectory, MergeLogFile);
        var kept = File.Exists(logPath)
            ? (await File.ReadAllLinesAsync(logPath, ct)).Where(l => l.Length > 0)
                .Select(l => JsonSerializer.Deserialize<MergeLogEntry>(l, LabCorpus.JsonLines)!)
                .Where(e => e.Kind != MergeLogKind.Merge && e.Tier != 2).ToList()
            : [];
        var log = new MergeLog(TimeProvider.System, kept);

        var resolver = services.GetRequiredService<EntityResolver>();
        var calibration = await CalibrateAsync(resolver, units, options, ct);
        var thresholds = calibration?.Thresholds ?? new ResolutionThresholds(options.High, options.Low);

        var run = await resolver.ResolveAsync(units, aliases, log, thresholds, options, ct);
        var graph = await services.GetRequiredService<GraphBuilder>().BuildAsync(units, run.Mentions, aliases, ct);
        var summarizer = services.GetRequiredService<DescriptionSummarizer>();

        var setup = $"{Environment.MachineName} · {settings.Model} (digest {settings.Digest}) · {atlas.Models.Embedding} · " +
                    $"input: {ExtractionCapture.Chapter07Folder}/captures/{ExtractionCapture.FullRunFile} ({units.Count} units; {extractionSetup}) · " +
                    $"{DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine();
        Console.WriteLine($"{"Tier",-4} {"Decides",-36} {"Nodes",6} {"Merges",7}");
        foreach (var t in run.Tiers)
            Console.WriteLine($"{t.Tier,-4} {t.Name,-36} {t.Nodes,6} {t.Merges,7}");
        Console.WriteLine("(Each count is the previous one minus that tier's merges, except tier 2, where the ROS rows split one id's mentions.)");
        Console.WriteLine($"Thresholds: High {thresholds.High:F3}, Low {thresholds.Low:F3} " +
                          (calibration is null ? "(from Atlas:Resolution: too few labelled pairs in this run to calibrate)" : "(calibrated on labelled pairs)"));
        Console.WriteLine($"Calls: {run.EmbeddingCalls} embedding, {run.AdjudicationCalls} adjudication, {summarizer.Calls} summarization");

        var capturesDir = LabPaths.CapturesDirectory;
        await File.WriteAllLinesAsync(logPath, run.Log.Entries.Select(e => JsonSerializer.Serialize(e, LabCorpus.JsonLines)), ct);
        await File.WriteAllLinesAsync(Path.Combine(capturesDir, ReviewFile), run.Review.Select(r => JsonSerializer.Serialize(r, LabCorpus.JsonLines)), ct);
        await File.WriteAllLinesAsync(Path.Combine(capturesDir, PairsFile), run.Pairs.Select(p => JsonSerializer.Serialize(p, LabCorpus.JsonLines)), ct);
        await File.WriteAllTextAsync(Path.Combine(capturesDir, GraphFile), JsonSerializer.Serialize(new { setup, graph }, LabCorpus.Json), ct);

        if (report)
        {
            Console.WriteLine();
            if (calibration is not null)
            {
                Console.WriteLine($"Calibration: {calibration.CalibrationPairs} pairs set the thresholds, {calibration.HeldOutPairs} held out (seed 42): " +
                                  $"{calibration.WrongMerges} labelled non-matches merged, {calibration.MissedMerges} true matches kept apart.");
                foreach (var (label, cosine) in calibration.SetBy)
                    Console.WriteLine($"  set by {label.A} ~ {label.B} ({(label.Match ? "match" : "non-match")}, cosine {cosine:F3})");
            }
            Console.WriteLine($"Before tier 2, service:ros came from: {string.Join(", ", run.Tier1Documents.GetValueOrDefault("service:ros") ?? ["(no mentions)"])}");
            Console.WriteLine("Possible homonyms:" + (run.Homonyms.Count == 0 ? " none" : ""));
            foreach (var h in run.Homonyms)
                Console.WriteLine($"  {h.EntityId}: lowest per-document cosine {h.LowestCosine:F3} across {string.Join(", ", h.DocumentIds)}");
            Console.WriteLine($"Review file: {run.Review.Count} items");
            foreach (var r in run.Review.Take(20))
                Console.WriteLine($"  {r.EntityId}{(r.OtherId is null ? "" : " ~ " + r.OtherId)}: {r.Reason}");
            Console.WriteLine($"Graph: {graph.Entities.Count} entities, {graph.Relationships.Count(r => r.Kind == "")} relationships, " +
                              $"{graph.Relationships.Count(r => r.Kind != "")} dated relationships; {graph.UnresolvedClaims} claims didn't resolve to an entity.");
            PrintQ3AndQ4(graph);
            await File.WriteAllTextAsync(Path.Combine(capturesDir, ReportFile), JsonSerializer.Serialize(new
            {
                setup, thresholds, calibration = calibration is null ? null : new { calibration.CalibrationPairs, calibration.HeldOutPairs, calibration.WrongMerges, calibration.MissedMerges },
                tiers = run.Tiers, run.EmbeddingCalls, run.AdjudicationCalls, summarizationCalls = summarizer.Calls,
                homonyms = run.Homonyms, review = run.Review,
            }, LabCorpus.Json), ct);
        }
        Console.WriteLine($"Merge log: {Relative(logPath)}");
        return 0;
    }

    private static async Task<CalibrationReport?> CalibrateAsync(EntityResolver resolver, IReadOnlyList<ExtractedUnit> units,
        ResolutionOptions options, CancellationToken ct)
    {
        var path = LabPaths.Resolve(PairLabels);
        if (!File.Exists(path)) return null;
        var labels = LoadPairs(path);
        var mentions = EntityResolver.Mentions(units);
        var wanted = labels.SelectMany(l => new[] { l.A, l.B }).ToHashSet(StringComparer.Ordinal);
        var vectors = await resolver.VectorsAsync(mentions.Where(m => wanted.Contains(m.OriginalId)).GroupBy(m => m.OriginalId),
            options.EmbeddingBatchSize, null, ct);
        var scored = labels.Where(l => vectors.ContainsKey(l.A) && vectors.ContainsKey(l.B))
            .Select(l => (l, CandidateScorer.Score(vectors[l.A], vectors[l.B]))).ToList();
        return scored.Count >= 4 && scored.Any(s => s.l.Match) ? ThresholdCalibrator.Calibrate(scored, 42) : null;
    }

    private static void PrintQ3AndQ4(ResolvedGraph graph)
    {
        const string route = "service:route-optimizer";
        var incidents = graph.Relationships.Where(r => r.Kind == "" && (r.SourceId == route || r.TargetId == route))
            .Select(r => r.SourceId == route ? r.TargetId : r.SourceId).Where(id => id.StartsWith("incident:", StringComparison.Ordinal))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Console.WriteLine($"Q3: incidents linked to {route}: {(incidents.Count == 0 ? "none" : string.Join(", ", incidents))}");

        var dated = graph.Relationships.Where(r => r.Kind != "")
            .Select(r => new DatedRelationship(r.SourceId, r.TargetId, r.Kind, r.ValidFrom, r.ValidTo, r.ValidToInferred,
                r.ObservedFrom, r.ObservedTo, r.Weight, r.TextUnitIds.ToHashSet())).ToList();
        foreach (var date in new[] { new DateOnly(2025, 3, 11), new DateOnly(2026, 3, 2) })
        {
            var leads = Timelines.AsOf(dated, $"LEADS:{route}", date).Select(d => d.SourceId + (d.ValidToInferred ? " (end inferred)" : "")).ToList();
            Console.WriteLine($"Q4: LEADS {route} as of {date:yyyy-MM-dd}: {(leads.Count == 0 ? "no dated evidence" : string.Join(", ", leads))}");
        }
    }

    // ---------------------------------------------------------------- merge-log

    public static async Task<int> MergeLogAsync(string entityId, CancellationToken ct)
    {
        var path = Path.Combine(LabPaths.CapturesDirectory, MergeLogFile);
        if (!File.Exists(path)) throw new LabUsageException($"'{Relative(path)}' doesn't exist. Run `resolve --report` first.");
        var entries = (await File.ReadAllLinesAsync(path, ct)).Where(l => l.Length > 0)
            .Select(l => JsonSerializer.Deserialize<MergeLogEntry>(l, LabCorpus.JsonLines)!).ToList();
        var history = History(entries, entityId);
        Console.WriteLine($"Merge log for {entityId}: {history.Count} entries");
        foreach (var e in history)
        {
            var signal = e.Verdict is not null ? $"verdict {e.Verdict}" : e.Score is double s ? $"cosine {s:F3}" : "alias row";
            Console.WriteLine($"  [{e.Kind}] tier {e.Tier} {e.AbsorbedId} -> {e.SurvivorId} ({signal}): {e.Reason}");
            if (e.EvidenceDocumentIds.Count > 0) Console.WriteLine($"      evidence: {string.Join(", ", e.EvidenceDocumentIds)}");
            if (e.MovedMentionIds.Count > 0) Console.WriteLine($"      moved mentions: {string.Join(", ", e.MovedMentionIds)}");
        }
        return 0;
    }

    // ---------------------------------------------------------------- show

    public static async Task<int> ShowAsync(string entityId, CancellationToken ct)
    {
        var path = Path.Combine(LabPaths.CapturesDirectory, GraphFile);
        if (!File.Exists(path)) throw new LabUsageException($"'{Relative(path)}' doesn't exist. Run `resolve --report` first.");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        var graph = json.RootElement.GetProperty("graph").Deserialize<ResolvedGraph>(LabCorpus.Json)!;
        var entity = graph.Entities.FirstOrDefault(e => e.Id == entityId);
        if (entity is null)
        {
            Console.WriteLine($"{entityId} is not in the resolved graph.");
            return 1;
        }

        Console.WriteLine($"{entity.Id}  {entity.Name} ({entity.Type})");
        Console.WriteLine($"  spellings: {string.Join(", ", entity.Names)}");
        Console.WriteLine($"  description: {entity.Description}");
        Console.WriteLine($"  mentions {entity.Mentions}, degree {entity.Degree}, aclGroups {string.Join(", ", entity.AclGroups)}, flagged {entity.Flagged}");
        Console.WriteLine($"  provenance: {string.Join(", ", entity.DocumentIds)} ({entity.TextUnitIds.Count} text units)");
        foreach (var r in graph.Relationships.Where(r => r.SourceId == entityId || r.TargetId == entityId))
            Console.WriteLine($"  {(r.Kind == "" ? "RELATED" : r.Kind)} {r.SourceId} -> {r.TargetId} (weight {r.Weight})");

        var logPath = Path.Combine(LabPaths.CapturesDirectory, MergeLogFile);
        if (File.Exists(logPath) && entityId != "service:route-optimizer")
        {
            var entries = (await File.ReadAllLinesAsync(logPath, ct)).Where(l => l.Length > 0)
                .Select(l => JsonSerializer.Deserialize<MergeLogEntry>(l, LabCorpus.JsonLines)!).ToList();
            var links = History(entries, entityId).Where(e => e.Kind == MergeLogKind.Merge &&
                History(entries, "service:route-optimizer").Contains(e)).ToList();
            Console.WriteLine(links.Count == 0
                ? "  No merge-log entry links it to service:route-optimizer."
                : $"  WARNING: {links.Count} merge-log entries link it to service:route-optimizer; fix the alias file, not the code.");
        }
        return 0;
    }

    private static string Relative(string path) => Path.GetRelativePath(LabPaths.RepositoryRoot, path).Replace('\\', '/');
}
