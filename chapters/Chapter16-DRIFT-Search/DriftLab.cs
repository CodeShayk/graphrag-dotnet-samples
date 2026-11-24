using System.Diagnostics;
using System.Text.Json;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Drift;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter16;

/// <summary>What the lab records for Q7 in each run (Section 16.5).</summary>
public sealed record Q7Checks(bool CitesAdr0051, bool CitesPm2025021, bool NamesAdr0051, bool StatesAbsence)
{
    public static Q7Checks Of(DriftAnswer answer) => new(
        answer.Citations.Any(c => c.DocumentId == "DOC-ADR-0051"),
        answer.Citations.Any(c => c.DocumentId == "DOC-PM-2025-021"),
        answer.Text.Contains("ADR-0051", StringComparison.Ordinal),
        new[] { "absence", "no retry", "no further", "none since", "no later", "weak evidence", "too short" }
            .Any(p => answer.Text.Contains(p, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>The ask command.</summary>
public static class DriftLab
{
    public static async Task<int> AskAsync(IServiceProvider services, string questionArg, CancellationToken ct)
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var embedding = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var answering = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("answering");   // validates
        var drift = services.GetRequiredService<IOptions<DriftSearchOptions>>().Value;
        var indexing = services.GetRequiredService<IOptions<IndexingOptions>>().Value;
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        string ollamaVersion;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            ollamaVersion = await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(answering.Model, ct);
            try
            {
                EmbeddingDigestCheck.EnsureMatches(OllamaServer.Short(await server.GetDigestAsync(embedding.Model, ct)), embedding);
            }
            catch (InvalidOperationException ex)
            {
                throw new LabUsageException(ex.Message);
            }
        }

        var (id, question) = LabQuestions.Resolve(questionArg);
        var (nominal, ceiling, waves) = DriftTrace.Envelope(drift.Depth, drift.PrimerFolds, drift.FollowUpsPerRound, drift.MaxDegreeOfParallelism);
        var setup = $"{Environment.MachineName} · {answering.Model} (digest {answering.Digest}) · num_ctx {answering.NumCtx} · " +
                    $"temperature {answering.Temperature}, seed {answering.Seed} · Ollama {ollamaVersion} · {storage.Provider} · " +
                    $"depth {drift.Depth}, {drift.PrimerReports} reports in {drift.PrimerFolds} folds, {drift.FollowUpsPerRound} follow-ups per round, " +
                    $"{drift.MaxDegreeOfParallelism} slots, repeat at {drift.RepeatSimilarity} · operator scope · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        Console.WriteLine($"Cache: Atlas:Indexing:CachePath = {Path.GetRelativePath(LabPaths.RepositoryRoot, indexing.CachePath)} holds only the " +
                          "extraction client's replies; answering calls use Chapter 4's in-memory cache, so every run starts cold.");
        if (answering.Temperature == 0)
            Console.WriteLine("The answering client samples at temperature 0 (greedy decoding): seeds change nothing, so repeated runs measure repeatability.");
        Console.WriteLine($"{id}: {question}");
        Console.WriteLine($"Envelope at depth {drift.Depth}: {nominal} answering calls nominal, at most {ceiling}; at most {waves} waves at {drift.MaxDegreeOfParallelism} slots");

        await using var scope = services.CreateAsyncScope();                     // one trace per question
        var clock = Stopwatch.StartNew();
        var result = await scope.ServiceProvider.GetRequiredService<DriftSearch>().AnswerAsync(question, ct);
        var seconds = clock.Elapsed.TotalSeconds;
        var trace = result.Trace;

        Console.WriteLine();
        Console.WriteLine("Primer answers:");
        foreach (var a in result.Primer)
            Console.WriteLine($"  {a.Id} score {a.Score}: {a.Citations.Count} citations; follow-ups: {string.Join(" | ", a.FollowUps)}");
        Console.WriteLine("Follow-ups:");
        foreach (var (f, outcome) in trace.FollowUps)
            Console.WriteLine($"  depth {f.Depth} (parent {f.ParentId}, score {f.ParentScore}) {outcome}: {f.Text}");
        foreach (var a in result.FollowUps)
            Console.WriteLine($"  {a.Id} score {a.Score}: cites {string.Join(", ", a.Citations.Select(c => c.DocumentId).Distinct())}");
        if (trace.DeadlineReachedAtDepth is { } d) Console.WriteLine($"Deadline reached before depth {d}: later rounds were skipped.");

        Console.WriteLine();
        Console.WriteLine(result.Answer.Text);
        Console.WriteLine();
        Console.WriteLine("Sources: " + (result.Answer.Citations.Count == 0 ? "none"
            : string.Join("; ", result.Answer.Citations.Select(c => $"[{c.Handle}] {c}"))));
        var byKind = trace.CallsByKind();
        int answeringCalls = byKind.Where(p => p.Key != "embed").Sum(p => p.Value);
        Console.WriteLine($"Calls: {string.Join(", ", byKind.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}"))} · answering {answeringCalls} " +
                          $"(nominal {nominal}, ceiling {ceiling}) · unread reports {trace.UnreadReports} · answers cut at reduce {result.Answer.Cut} · " +
                          $"unsupplied D handles {result.Answer.Unsupplied}");
        Console.WriteLine($"Tokens: input {trace.Calls.Sum(c => c.InputTokens ?? 0)}, output {trace.Calls.Sum(c => c.OutputTokens ?? 0)} · wall-clock {seconds:F1} s");
        Q7Checks? checks = null;
        if (id == "Q7")
        {
            checks = Q7Checks.Of(result.Answer);
            Console.WriteLine($"Q7: cites DOC-ADR-0051 {Yes(checks.CitesAdr0051)}, cites DOC-PM-2025-021 {Yes(checks.CitesPm2025021)}, " +
                              $"names ADR-0051 {Yes(checks.NamesAdr0051)}, states the absence as such {Yes(checks.StatesAbsence)} (read it yourself)");
        }

        var capture = Path.Combine(LabPaths.CapturesDirectory, $"ask-{id.ToLowerInvariant()}-depth{drift.Depth}-seed{answering.Seed}.json");
        await File.WriteAllTextAsync(capture, JsonSerializer.Serialize(new
        {
            setup, id, question, seconds, answer = result.Answer, checks,
            primer = result.Primer, followUps = result.FollowUps,
            asked = trace.FollowUps.Select(f => new { f.FollowUp.Text, f.FollowUp.Depth, f.FollowUp.ParentId, f.Outcome }),
            calls = trace.Calls, trace.DeadlineReachedAtDepth, trace.UnreadReports,
        }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, capture)}");
        return 0;

        static string Yes(bool b) => b ? "yes" : "no";
    }
}
