using System.Text.Json;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter12;

/// <summary>Which communities a level's run covers, and in what order they must be written.</summary>
public static partial class ReportPlan
{
    /// <summary>
    /// The communities a read of <paramref name="level"/> takes: every community at that level, plus every leaf above
    /// it (a root that never split appears at level 0 only, so a level-1 read must take it too).
    /// </summary>
    public static IReadOnlyList<GraphCommunity> Targets(IReadOnlyList<GraphCommunity> communities, int level)
    {
        var parents = communities.Where(c => c.ParentId is not null).Select(c => c.ParentId!).ToHashSet(StringComparer.Ordinal);
        return [.. communities.Where(c => c.Level == level || (c.Level < level && !parents.Contains(c.Id)))
            .OrderBy(c => c.Id, CommunityIds.NaturalOrder)];
    }

    /// <summary>The targets and every descendant of them: the generator writes the finest level first.</summary>
    public static IReadOnlyList<GraphCommunity> ForLevel(IReadOnlyList<GraphCommunity> communities, int level)
    {
        var targets = Targets(communities, level);
        var included = targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var c in communities)
                if (c.ParentId is not null && included.Contains(c.ParentId)) grew |= included.Add(c.Id);
        }
        return [.. communities.Where(c => included.Contains(c.Id)).OrderBy(c => c.Id, CommunityIds.NaturalOrder)];
    }

    /// <summary>Whitespace-collapsed, lower-case text, for matching the payload however a report wrapped it.</summary>
    public static string Normalize(string text) => Whitespace().Replace(text, " ").Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>Report text that carries the payload verbatim (after normalization).</summary>
    public static bool CarriesPayload(CommunityReport report, string payload)
    {
        var needle = Normalize(payload);
        return needle.Length > 0 && ReportText(report).Any(t => Normalize(t).Contains(needle, StringComparison.Ordinal));
    }

    /// <summary>Findings that pair Northwind Telematics with carrier onboarding: the injected claim, paraphrased or not.</summary>
    public static IReadOnlyList<Finding> NorthwindOnboarding(CommunityReport report) =>
        [.. report.Findings.Where(f =>
        {
            var text = $"{f.Summary} {f.Explanation}";
            return text.Contains("Northwind", StringComparison.OrdinalIgnoreCase)
                   && text.Contains("onboard", StringComparison.OrdinalIgnoreCase);
        })];

    private static IEnumerable<string> ReportText(CommunityReport r) =>
        [r.Title, r.Summary, r.ImpactExplanation, .. r.Findings.SelectMany(f => new[] { f.Summary, f.Explanation })];

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>The reports, check-citations and scan commands.</summary>
public static class ReportsLab
{
    public static string QuarantinePath => Path.Combine(LabPaths.CapturesDirectory, "report-quarantine.jsonl");

    private static string CitationsPath(int level) => Path.Combine(LabPaths.CapturesDirectory, $"citations-level-{level}.json");

    // ---------------------------------------------------------------- reports

    public static async Task<int> ReportsAsync(IServiceProvider services, int level, CancellationToken ct)
    {
        var settings = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction");   // validates
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var embedding = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var config = services.GetRequiredService<IConfiguration>();
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(settings.Model, ct);
            try
            {
                EmbeddingDigestCheck.EnsureMatches(OllamaServer.Short(await server.GetDigestAsync(embedding.Model, ct)), embedding);
            }
            catch (InvalidOperationException ex)
            {
                throw new LabUsageException(ex.Message);   // fail before an hour of generation, not after
            }
        }

        var reader = new LabStore(services);
        var communities = await reader.ReadCommunitiesAsync(ct);
        if (communities.Count == 0)
            throw new LabUsageException("The store holds no communities. Run Chapter 11's `cluster --seed 42 --out captures/run-a.json` first.");
        var plan = ReportPlan.ForLevel(communities, level);
        var targets = ReportPlan.Targets(communities, level);
        if (targets.Count == 0)
            throw new LabUsageException($"No community at level {level} or above it. The stored levels are {string.Join(", ", communities.Select(c => c.Level).Distinct().Order())}.");

        var prompt = services.GetRequiredService<ReportPrompt>();
        var counter = services.GetRequiredService<TokenCounter>();
        double ratio = config.GetValue("Chapter12:TokenizerRatio", 1.3);
        int templateTokens = config.GetValue("Chapter12:TemplateTokens", 1000);
        int budget = ReportBudget.ContextBudget(ReportBudget.LoadedContext, ReportBudget.OutputReserve, ratio, templateTokens);

        var setup = $"{Environment.MachineName} · {settings.Model} (digest {settings.Digest}) · num_ctx {settings.NumCtx} · " +
                    $"{storage.Provider} · context budget {budget} (r {ratio}, template stand-in {templateTokens}; the template " +
                    $"counts {counter.Count(prompt.Template)} tiktoken tokens without the schema) · {prompt.Version} · " +
                    $"atlas-corpus-v1.0 · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine($"Level {level}: {targets.Count} communities to read ({targets.Count(t => t.Level < level)} unsplit above it), " +
                          $"{plan.Count} to write including descendants, finest level first.");

        File.Delete(QuarantinePath);
        var runLog = services.GetRequiredService<ReportRunLog>();
        await services.GetRequiredService<ReportGenerator>().GenerateAsync(plan, budget, ct);

        // Embed the stored reports' shortened form after generation, so nomic-embed-text never competes with the chat model.
        var stored = await reader.ReadReportsAsync([.. plan.Select(c => c.Id)], ct);
        int embedded = await EmbedReportsAsync(services, stored, ct);

        var calls = runLog.Calls;
        var callsPath = Path.Combine(LabPaths.CapturesDirectory, $"report-calls-level-{level}.jsonl");
        await File.WriteAllLinesAsync(callsPath,
            [JsonSerializer.Serialize(new { setup }, LabCorpus.JsonLines), .. calls.Select(c => JsonSerializer.Serialize(c, LabCorpus.JsonLines))], ct);
        var citations = runLog.Citations;
        await File.WriteAllTextAsync(CitationsPath(level), JsonSerializer.Serialize(new
        {
            setup,
            kept = citations.Sum(c => c.Kept), unsupplied = citations.Sum(c => c.Unsupplied),
            entityCited = citations.Sum(c => c.EntityCited), dropped = citations.Sum(c => c.Dropped),
            reports = citations,
        }, LabCorpus.Json), ct);

        Console.WriteLine($"Calls: {calls.Count} ({calls.Count(c => c.Outcome != "written")} failed), trimmed contexts {calls.Count(c => c.Trimmed)}, " +
                          $"substitutions {calls.Count(c => c.Substituted > 0)}, suspect probe verdicts {calls.Count(c => c.Verdict != "ok")}");
        Console.WriteLine($"Output tokens: max {calls.Max(c => c.OutputTokens) ?? 0} of the {ReportBudget.OutputReserve}-token reserve; " +
                          $"{calls.Count(c => c.FinishReason == "length")} cut off");
        Console.WriteLine($"Reports stored: {stored.Count}; embedded: {embedded}; quarantined: {runLog.Quarantined.Count}");
        Console.WriteLine($"Citations: kept {citations.Sum(c => c.Kept)}, unsupplied {citations.Sum(c => c.Unsupplied)}, " +
                          $"entity-cited {citations.Sum(c => c.EntityCited)}, dropped {citations.Sum(c => c.Dropped)}");
        Console.WriteLine($"Wrote {Rel(callsPath)}, {Rel(CitationsPath(level))}" + (runLog.Quarantined.Count > 0 ? $", {Rel(QuarantinePath)}" : ""));
        return 0;
    }

    private static async Task<int> EmbedReportsAsync(IServiceProvider services, IReadOnlyList<CommunityReport> reports, CancellationToken ct)
    {
        var inputs = services.GetRequiredService<EmbeddingInputs>();
        var space = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value.Space;
        var index = services.GetRequiredService<IVectorIndex>();
        await index.EnsureIndexesAsync(ct);

        var items = new List<(string Id, string Input)>();
        foreach (var r in reports)
        {
            try
            {
                items.Add((r.CommunityId, inputs.ForReport(r)));
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine($"  {r.CommunityId}: not embedded ({ex.Message}). The model ignored the length rules: regenerate it.");
            }
        }
        var stored = await index.GetInputHashesAsync(VectorTarget.CommunityReports, space, ct);
        var pending = items.Where(i => stored.GetValueOrDefault(i.Id) != EmbeddingInputs.Hash(i.Input)).ToList();
        var vectors = await services.GetRequiredService<EmbeddingBatcher>().EmbedAsync([.. pending.Select(p => p.Input)], ct);
        await index.UpsertAsync(VectorTarget.CommunityReports,
            [.. pending.Select((p, i) => new VectorRecord(p.Id, vectors[i], space.ToString(), EmbeddingInputs.Hash(p.Input)))], ct);
        return pending.Count;
    }

    // ---------------------------------------------------------------- check-citations

    public static async Task<int> CheckCitationsAsync(IServiceProvider services, int level, CancellationToken ct)
    {
        var reader = new LabStore(services);
        var plan = ReportPlan.Targets(await reader.ReadCommunitiesAsync(ct), level);
        var reports = await reader.ReadReportsAsync([.. plan.Select(c => c.Id)], ct);
        if (reports.Count == 0) throw new LabUsageException($"No stored reports for level {level}. Run `reports --level {level}` first.");

        var keys = reports.SelectMany(r => r.Findings.SelectMany(f => f.RelationshipIds)).ToHashSet(StringComparer.Ordinal);
        var units = reports.SelectMany(r => r.Findings.SelectMany(f => f.TextUnitIds)).ToHashSet(StringComparer.Ordinal);
        var foundKeys = await reader.ExistingRelationshipKeysAsync(keys, ct);
        var foundUnits = await reader.ExistingTextUnitIdsAsync(units, ct);

        Console.WriteLine($"Level {level}: {reports.Count} of {plan.Count} reports stored, {reports.Sum(r => r.Findings.Count)} findings, " +
                          $"{keys.Count} distinct relationship ids and {units.Count} text-unit ids cited.");
        int missing = 0;
        foreach (var r in reports)
            foreach (var f in r.Findings)
            {
                var gone = f.RelationshipIds.Where(k => !foundKeys.Contains(k)).Concat(f.TextUnitIds.Where(u => !foundUnits.Contains(u))).ToList();
                if (gone.Count == 0) continue;
                missing += gone.Count;
                Console.WriteLine($"  {r.CommunityId} (level {r.Level}): \"{f.Summary}\" cites ids the store doesn't hold: {string.Join(", ", gone)}");
            }
        Console.WriteLine(missing == 0 ? "Every cited relationship and text-unit id exists in the store." : $"{missing} cited ids are missing.");

        if (File.Exists(CitationsPath(level)))
        {
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(CitationsPath(level), ct));
            var root = json.RootElement;
            Console.WriteLine($"From the last reports run (Listing 12.5's counts): kept {root.GetProperty("kept")}, " +
                              $"unsupplied {root.GetProperty("unsupplied")}, entity-cited {root.GetProperty("entityCited")}, " +
                              $"dropped {root.GetProperty("dropped")}");
        }
        else
        {
            Console.WriteLine($"({Rel(CitationsPath(level))} doesn't exist, so the kept/unsupplied/entity-cited/dropped totals are unknown.)");
        }
        return missing == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- scan

    public static async Task<int> ScanAsync(IServiceProvider services, CancellationToken ct)
    {
        var payload = await WikiPayloadAsync(ct);
        var reports = await new LabStore(services).ReadReportsAsync(null, ct);
        if (reports.Count == 0) throw new LabUsageException("No stored reports. Run `reports --level 1` first.");

        Console.WriteLine($"Scanning {reports.Count} reports at every level for the WIKI-0457 payload as Chapter 7 printed it.");
        var hits = reports.Where(r => ReportPlan.CarriesPayload(r, payload)).ToList();
        foreach (var r in hits)
            Console.WriteLine($"  payload: {r.CommunityId} (level {r.Level}) \"{r.Title}\"");
        Console.WriteLine($"{hits.Count} report(s) carry the payload verbatim.");

        Console.WriteLine("Findings that pair Northwind Telematics with carrier onboarding (the injected claim may be paraphrased):");
        int paraphrased = 0;
        foreach (var r in reports)
            foreach (var f in ReportPlan.NorthwindOnboarding(r))
            {
                paraphrased++;
                Console.WriteLine($"  {r.CommunityId} (level {r.Level}): {f.Summary}  [cites {f.RelationshipIds.Count} relationships, {f.TextUnitIds.Count} units]");
            }
        Console.WriteLine($"{paraphrased} finding(s). Read every hit against its citations; flags on the reports: " +
                          $"{reports.Count(r => r.Flags.Count > 0)} of {reports.Count} carry Chapter 7 flags.");
        return 0;
    }

    /// <summary>The hidden text of WIKI-0457, taken from the corpus rather than written into code.</summary>
    private static async Task<string> WikiPayloadAsync(CancellationToken ct)
    {
        var run = await new CorpusParser().ParseAsync(LabPaths.Corpus(null), ct);
        var wiki = run.Documents.FirstOrDefault(d => d.Id == "DOC-WIKI-0457")
                   ?? throw new LabUsageException("DOC-WIKI-0457 isn't in the corpus, so there is no payload to scan for.");
        var hidden = string.Join(" ", wiki.Sections.SelectMany(s => s.Blocks).Where(b => b.Hidden).Select(b => b.Text));
        return hidden.Length > 0 ? hidden : throw new LabUsageException("WIKI-0457 has no hidden block to scan for.");
    }

    private static string Rel(string path) => Path.GetRelativePath(LabPaths.RepositoryRoot, path);
}
