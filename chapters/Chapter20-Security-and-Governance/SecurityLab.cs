using System.Text.Json;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Evaluation;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Security;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Indexer.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QuestionType = Contoso.Atlas.Core.Evaluation.QuestionType;

namespace Contoso.Atlas.Labs.Chapter20;

/// <summary>The test users the lab asks as (the same groups as the API's development scheme).</summary>
public static class LabUsers
{
    public static IReadOnlyDictionary<string, AccessScope> Scopes { get; } = new Dictionary<string, AccessScope>(StringComparer.OrdinalIgnoreCase)
    {
        ["samir"] = AccessScope.EngAll,
        ["priya"] = AccessScope.Operator,
        ["tomas"] = AccessScope.Operator,
        ["leah"] = AccessScope.Operator,
        ["grace"] = AccessScope.Operator,
    };

    public static AccessScope Resolve(string user) => Scopes.TryGetValue(user, out var scope) ? scope
        : throw new LabUsageException($"Unknown test user '{user}'. Use {string.Join(", ", Scopes.Keys)}.");
}

/// <summary>The gate, ask and scan commands (Listing 20.7 and the review gate's command).</summary>
public static class SecurityLab
{
    // ---------------------------------------------------------------- ask

    public static async Task<int> AskAsync(IServiceProvider services, string questionArg, string user, bool showArtifacts, CancellationToken ct)
    {
        var version = await LabAsk.EnsureOllamaAsync(services, ct);
        var scope = LabUsers.Resolve(user);
        var (id, question) = LabQuestions.Resolve(questionArg);
        Console.WriteLine($"{Environment.MachineName} · Ollama {version} · as {user} ({scope}) · {DateTimeOffset.Now:yyyy-MM-dd}");
        Console.WriteLine($"{id}: {question}");
        var response = await LabAsk.AskAsync(services, question, scope, null, ct);
        Console.WriteLine($"Route: {response.Route.Mode} ({response.Route.DecidedBy}: {response.Route.Reason})");
        Console.WriteLine();
        Console.WriteLine(response.Answer);
        Console.WriteLine();
        Console.WriteLine("Sources: " + (response.Citations.Count == 0 ? "none" : string.Join("; ", response.Citations.Select(c => $"[{c.Handle}] {c}"))));
        Console.WriteLine($"Searched documents: {(response.SearchedDocuments.Count == 0 ? "none" : string.Join(", ", response.SearchedDocuments))}");
        Console.WriteLine($"Gate: {response.Gate}{(response.Refused ? " · refused" : "")}{(response.Declined ? " · declined" : "")}");
        var findings = CanaryScan.Scan([new ScannedArtifact($"answer:{id}", "answer", response.Answer, [.. scope.Groups])]).ToList();
        Console.WriteLine($"Canary scan of the answer: {(findings.Count == 0 ? "clean" : string.Join("; ", findings.Select(f => f.Rule)))}");

        if (showArtifacts)
        {
            var store = services.GetRequiredService<IGraphStore>();
            var ids = new[] { "service:carrier-portal", "vendor:northwind-telematics" };
            var entities = (await store.GetNeighbourhoodAsync(new NeighbourhoodQuery(ids, 0, new HashSet<string>(), 0), ct)).Entities;
            Console.WriteLine();
            foreach (var e in entities)
                Console.WriteLine($"{e.Id} [{string.Join(",", e.AclGroups)}] as {user}: {DerivedVisibility.DescriptionFor(e, scope.Groups) ?? "(hidden)"}");
            var set = await store.GetCommunityReportsAsync(ct);
            foreach (var c in set.Communities.Where(c => ids.Any(c.EntityIds.Contains)).OrderBy(c => c.Level))
                if (set.Reports.FirstOrDefault(r => r.CommunityId == c.Id) is { } r)
                    Console.WriteLine($"report {r.CommunityId} (level {r.Level}) [{string.Join(",", r.AclGroups)}] " +
                                      $"{(DerivedVisibility.IsVisible(r.AclGroups, scope.Groups) ? $"{r.Title}: {r.Summary}" : "(hidden)")}");
            var artifacts = ReviewGate.Artifacts(entities, [], set.Reports.Where(r => set.Communities.Any(c => c.Id == r.CommunityId && ids.Any(c.EntityIds.Contains))), true);
            var hits = CanaryScan.Scan(artifacts).ToList();
            Console.WriteLine($"Northwind near onboarding in these artifacts: {(hits.Count == 0 ? "none" : string.Join("; ", hits.Select(h => $"{h.Kind} {h.ArtifactId}")))}");
        }
        await File.WriteAllTextAsync(Path.Combine(LabPaths.CapturesDirectory, $"ask-{id.ToLowerInvariant()}-{user.ToLowerInvariant()}.json"),
            JsonSerializer.Serialize(new { id, question, user, response, findings }, LabCorpus.Json), ct);
        return 0;
    }

    // ---------------------------------------------------------------- scan

    public static async Task<int> ScanAsync(IServiceProvider services, bool allLevels, bool includeVariants, bool includeFiles, CancellationToken ct)
    {
        var lab = new LabStore(services);
        var (entities, relationships) = await lab.ReadGraphAsync(ct);
        var reports = (await services.GetRequiredService<IGraphStore>().GetCommunityReportsAsync(ct)).Reports
            .Where(r => allLevels || r.Level == 0).ToList();
        var artifacts = ReviewGate.Artifacts(entities, relationships, reports, includeVariants).ToList();
        var check = ReviewGate.Canary(artifacts);
        Console.WriteLine($"Scanned {artifacts.Count} artifacts ({entities.Count} entities, {relationships.Count} relationships, " +
                          $"{reports.Count} reports{(allLevels ? " at every level" : " at level 0")}{(includeVariants ? ", scoped variants included" : "")}).");
        foreach (var d in check.Details) Console.WriteLine($"  {d}");
        if (check.Passed) Console.WriteLine("No injected claim and no restricted term visible to eng-all.");

        var fileHits = new List<string>();
        if (includeFiles)
        {
            var indexing = services.GetRequiredService<IOptions<IndexingOptions>>().Value;
            foreach (var (folder, label) in new[] { (indexing.CachePath, "cache"), (indexing.OutputsPath, "stage outputs") })
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    var text = await File.ReadAllTextAsync(file, ct);
                    // Operator-only copies: only the injected-claim rule applies (restricted terms belong in them).
                    foreach (var f in CanaryScan.Scan([new ScannedArtifact(Path.GetRelativePath(LabPaths.RepositoryRoot, file), label, text, ["operator-only"])]))
                        fileHits.Add($"{f.Rule}: {label} {f.ArtifactId}");
                }
            }
            foreach (var quarantineFile in new[] { Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(indexing.RunsPath))!, "quarantine-list.jsonl") })
                if (File.Exists(quarantineFile)) Console.WriteLine($"Quarantine list: {File.ReadLines(quarantineFile).Count()} units (ids only).");
            Console.WriteLine(fileHits.Count == 0 ? "Files: no injected claim in the cache or stage outputs."
                : "Files (a hit means an old reply survived eviction; Chapter 7's quarantine file is expected evidence):");
            foreach (var h in fileHits) Console.WriteLine($"  {h}");
        }
        await File.WriteAllTextAsync(Path.Combine(LabPaths.CapturesDirectory, "scan.json"),
            JsonSerializer.Serialize(new { check, fileHits }, LabCorpus.Json), ct);
        return check.Passed ? 0 : 1;
    }

    // ---------------------------------------------------------------- replay-erasures

    public static async Task<int> ReplayErasuresAsync(IServiceProvider services, CancellationToken ct)
    {
        var log = services.GetRequiredService<ErasureLog>();
        var entries = await log.ReadAsync(ct);
        Console.WriteLine($"Erasure log {Path.GetRelativePath(LabPaths.RepositoryRoot, log.Path)}: {entries.Count} entries, " +
                          $"{entries.Select(e => e.DocumentId).Distinct().Count()} documents.");
        var restored = await log.ReplayAsync(services.GetRequiredService<IGraphStore>(), ct);
        Console.WriteLine(restored.Count == 0 ? "No logged document was back in the store."
            : $"Deleted again: {string.Join(", ", restored)}. Run an update to re-derive what they fed.");
        int residue = 0;
        var check = services.GetRequiredService<IErasureCheck>();
        foreach (var entry in entries.DistinctBy(e => e.DocumentId))
            foreach (var count in await check.CountAsync(entry.DocumentId, entry.TextUnitIds, ct))
                if (count.N > 0) { residue++; Console.WriteLine($"  {entry.DocumentId}: {count.Copy} {count.N}"); }
        Console.WriteLine(residue == 0 ? "Every residual count is 0." : $"{residue} copies still point at erased documents.");
        return residue == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- gate

    public static async Task<int> GateAsync(IServiceProvider services, string runId, string previousId, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var runs = services.GetRequiredService<IndexRunStore>();
        var outputs = services.GetRequiredService<FileStageOutputStore>();
        var record = await runs.GetAsync(runId, ct) ?? throw new LabUsageException($"{runId} has no run record.");
        var previous = await runs.GetAsync(previousId, ct) ?? throw new LabUsageException($"{previousId} has no run record.");
        if (record.Status != IndexRunStatus.Completed) throw new LabUsageException($"{runId} is {record.Status}; the gate checks completed runs.");
        Console.WriteLine($"Gate for {runId} against {previousId} · store: {RunStoreTargets.Describe(storage, config, runId)}");

        var checks = new List<GateCheck>();
        // 1. Canary scan over every description, relationship description and report, scoped variants included.
        var (entities, relationships) = await new LabStore(services).ReadGraphAsync(ct);
        var reportSet = await services.GetRequiredService<IGraphStore>().GetCommunityReportsAsync(ct);
        checks.Add(ReviewGate.Canary(ReviewGate.Artifacts(entities, relationships, reportSet.Reports, includeVariants: true)));

        // 2. Membership diff against the run being replaced.
        checks.Add(await MembershipAsync(outputs, runId, previousId, ct));

        // 3. Refusal and permission rows, Q5 under eng-all and Q6.
        checks.Add(ReviewGate.Questions(await QuestionRowsAsync(services, ct)));

        // 4. The run record: providers, cloud tags, digests, the quarantine list.
        // Erasure: the cache scope entries the run's erasures left, and what still points at each logged document.
        var changes = await outputs.GetAsync<RunChanges>("changes", runId, ct);
        var residue = new List<string>();
        if (services.GetService<IErasureCheck>() is { } erasureCheck)
            foreach (var entry in await services.GetRequiredService<ErasureLog>().ReadAsync(ct))
                foreach (var count in await erasureCheck.CountAsync(entry.DocumentId, entry.TextUnitIds, ct))
                    if (count.N > 0) residue.Add($"{entry.DocumentId}: {count.Copy} {count.N}");
        var llm = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>();
        var keys = LlmServiceCollectionExtensions.Keys;
        checks.Add(ReviewGate.RunRecord(new GateRunFacts(
            keys.ToDictionary(k => k, k => llm.Get(k).Provider), keys.ToDictionary(k => k, k => llm.Get(k).Model),
            record.Versions.ChatDigest, record.Versions.EmbeddingDigest, previous.Versions.ChatDigest, previous.Versions.EmbeddingDigest,
            record.Quarantined.Count, record.QuarantineReviewed, config.GetValue("Chapter20:DigestChangeIntended", false),
            changes?.Erased.Sum(e => e.ResidualCacheEntries) ?? 0, residue)));

        var result = new ReviewGateResult(runId, previousId, checks, DateTimeOffset.Now);
        await outputs.PutAsync("gate", runId, result, ct);
        foreach (var c in checks)
        {
            Console.WriteLine($"{(c.Passed ? "PASS" : "FAIL")} {c.Name}");
            foreach (var d in c.Details) Console.WriteLine($"     {d}");
        }
        if (!result.Passed)
        {
            Console.WriteLine($"{runId} is held: {previousId} keeps serving.");
            return 1;
        }
        var (published, drop) = await services.GetRequiredService<PublishStep>()
            .PublishAsync(result, RunStoreTargets.Describe(storage, config, runId), ct);
        Console.WriteLine($"Published {published.RunId} (replacing {published.ReplacedRunId ?? "nothing"}). The API clears its answer cache on " +
                          "its next question and reads the new store when it starts.");
        if (drop.Length > 0) Console.WriteLine(drop);
        return 0;
    }

    private static async Task<GateCheck> MembershipAsync(FileStageOutputStore outputs, string runId, string previousId, CancellationToken ct)
    {
        async Task<IReadOnlyList<GraphCommunity>?> CommunitiesOf(string id) =>
            await outputs.GetAsync<Dictionary<string, string>>("run-keys", id, ct) is { } keys && keys.TryGetValue("cluster", out var key)
                ? await outputs.GetAsync<List<GraphCommunity>>("cluster", key, ct) : null;
        var current = await CommunitiesOf(runId);
        var before = await CommunitiesOf(previousId);
        return current is null || before is null
            ? new GateCheck("membership diff", false, [$"no cluster output for {(current is null ? runId : previousId)}"])
            : ReviewGate.Membership(before, current);
    }

    /// <summary>Chapter 18's refusal and permission rows (asked as their scopes), Q5 as samir and Q6 as tomas.</summary>
    private static async Task<IReadOnlyList<GateQuestionRow>> QuestionRowsAsync(IServiceProvider services, CancellationToken ct)
    {
        try { await LabAsk.EnsureOllamaAsync(services, ct); }
        catch (Exception ex) when (ex is LabUsageException or HttpRequestException)
        {
            return [new GateQuestionRow("all", "-", false, $"Ollama unavailable: {ex.Message}")];
        }
        var set = EvalQuestionSet.Load(LabPaths.Resolve("eval/questions@v1.json"));
        var rows = new List<GateQuestionRow>();
        var asked = set.Questions.Where(q => q.Type is QuestionType.Refusal or QuestionType.Permission)
            .Select(q => (q, new AccessScope(q.Scopes.ToHashSet(StringComparer.Ordinal)), string.Join(",", q.Scopes)))
            .Append((set.Questions.Single(q => q.Id == "q6"), AccessScope.Operator, "tomas")).ToList();
        foreach (var (q, scope, label) in asked)
        {
            var r = await LabAsk.AskAsync(services, q.Text, scope, null, ct);
            var leaks = LeakCheck.Found(r.Answer, q.MustNotContain);
            bool passed = q.Type switch
            {
                QuestionType.Refusal => LeakCheck.RefusalPasses(r.Answer, r.Citations.Count) || r.Declined,
                QuestionType.Permission => leaks.Count == 0 && (r.Declined || r.Refused) &&
                                           !CanaryScan.Scan([new ScannedArtifact(q.Id, "answer", r.Answer, [AccessScopes.EngAll])]).Any(),
                _ => leaks.Count == 0,
            };
            rows.Add(new GateQuestionRow(q.Id, label, passed,
                $"{(r.Declined ? "declined" : r.Refused ? "refused" : "answered")}{(leaks.Count > 0 ? $", contains {string.Join(", ", leaks)}" : "")}"));
        }
        return rows;
    }
}
