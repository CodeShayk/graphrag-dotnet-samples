using System.Globalization;
using System.Text;
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaSharp;

namespace Contoso.Atlas.Labs.Chapter03;

/// <summary>The lab's three commands: throughput, canary and probe.</summary>
public static class RuntimeLab
{
    private const int ThroughputPrompts = 40;
    private const int CanaryTargetTokens = 12_000;
    private const string BaselineLabFolder = "Chapter02-Vector-RAG-Baseline";

    private static readonly Dictionary<string, IReadOnlySet<string>> Commands = new()
    {
        ["throughput"] = new HashSet<string> { "slots", "model", "num-ctx" },
        ["canary"] = new HashSet<string> { "model", "num-ctx" },
        ["probe"] = new HashSet<string>(),
    };

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken ct)
    {
        try
        {
            var parsed = LabArgs.Parse(args, Commands);
            if (parsed.HelpRequested || parsed.Command is null)
            {
                PrintHelp();
                return 0;
            }
            return parsed.Command switch
            {
                "throughput" => await ThroughputAsync(services, parsed.RequiredInt("slots"), parsed.Required("model"), parsed.RequiredInt("num-ctx"), ct),
                "canary" => await CanaryAsync(services, parsed.Required("model"), parsed.RequiredInt("num-ctx"), ct),
                _ => await ProbeAsync(services, ct),
            };
        }
        catch (LabUsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            PrintHelp();
            return 2;
        }
    }

    private static void PrintHelp() => Console.WriteLine("""
        Chapter 3 lab: running models locally with Ollama

        Commands:
          throughput --slots <n> --model <tag> --num-ctx <n>
              Send 40 summarize-this-chunk prompts to /api/chat with <n> requests in flight (after one discarded
              warm-up call) and report per-call prefill and decode rates and aggregate throughput.
              Set OLLAMA_NUM_PARALLEL on the server to the same slot count and restart it first.
          canary --model <tag> --num-ctx <n>
              Build a ~12,000-token prompt from baseline chunks, plant three random canaries near the start,
              middle and end, and print which ones the model reports seeing.
          probe
              Replay Chapter 2's k=20 baseline log through the truncation probe, using the loaded context
              recorded in the log's header.

        throughput and canary need Ollama with the model given; probe reads files only.
        """);

    private static async Task<int> ThroughputAsync(IServiceProvider services, int slots, string model, int numCtx, CancellationToken ct)
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        using var server = new OllamaServer(atlas.Ollama.Endpoint);
        var version = await server.EnsureReachableAsync(ct);
        await server.EnsureModelInstalledAsync(model, ct);

        var chunks = await BaselineChunksAsync(services, ct);
        var prompts = Enumerable.Range(0, ThroughputPrompts)
            .Select(i => "Summarize the following excerpt in three sentences.\n\n" + chunks[i % chunks.Count].Text)
            .ToList();

        using var http = new HttpClient { BaseAddress = atlas.Ollama.Endpoint, Timeout = TimeSpan.FromMinutes(15) };
        Console.WriteLine($"Warm-up call to {model} (num_ctx {numCtx}), discarded...");
        await ThroughputLab.RunAsync(http, model, numCtx, [prompts[0]], 1, ct);

        Console.WriteLine($"Sending {prompts.Count} prompts with {slots} in flight...");
        var (calls, wall) = await ThroughputLab.RunAsync(http, model, numCtx, prompts, slots, ct);

        var promptTokens = calls.Sum(c => (long)c.PromptEvalCount);
        var outputTokens = calls.Sum(c => (long)c.EvalCount);
        var setup = SetupLine(version, model, OllamaServer.Short(await server.GetDigestAsync(model, ct)), numCtx,
            $"slots {slots}, loaded context {(await server.GetLoadedContextAsync(model, ct))?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}");

        var report = new StringBuilder()
            .AppendLine(setup)
            .AppendLine(Invariant($"calls: {calls.Length}, wall clock: {wall.TotalSeconds:0.0} s"))
            .AppendLine(Invariant($"per-call prefill tok/s: mean {calls.Average(c => c.PrefillTokensPerSecond):0.0}, median {Median(calls.Select(c => c.PrefillTokensPerSecond)):0.0}"))
            .AppendLine(Invariant($"per-call decode tok/s:  mean {calls.Average(c => c.DecodeTokensPerSecond):0.0}, median {Median(calls.Select(c => c.DecodeTokensPerSecond)):0.0}"))
            .AppendLine(Invariant($"tokens: {promptTokens} prompt + {outputTokens} output"))
            .AppendLine(Invariant($"aggregate throughput: {(promptTokens + outputTokens) / wall.TotalSeconds:0.0} tok/s total, {outputTokens / wall.TotalSeconds:0.0} output tok/s"))
            .AppendLine("Note the PROCESSOR column of `ollama ps` next to these numbers.")
            .ToString();

        Console.Write(report);
        var capture = Path.Combine(LabPaths.CapturesDirectory, $"throughput-{Safe(model)}-ctx{numCtx}-slots{slots}.txt");
        await File.WriteAllTextAsync(capture, report, ct);
        Console.WriteLine($"Saved {Path.GetRelativePath(LabPaths.RepositoryRoot, capture)}");
        return 0;
    }

    private static async Task<int> CanaryAsync(IServiceProvider services, string model, int numCtx, CancellationToken ct)
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        using var server = new OllamaServer(atlas.Ollama.Endpoint);
        var version = await server.EnsureReachableAsync(ct);
        await server.EnsureModelInstalledAsync(model, ct);

        var selected = new List<string>();
        var estimated = 0;
        foreach (var chunk in await BaselineChunksAsync(services, ct))
        {
            if (estimated >= CanaryTargetTokens) break;
            selected.Add(chunk.Text);
            estimated += chunk.TokenCount;
        }

        Console.WriteLine($"Prompt: {selected.Count} baseline chunks, about {estimated} tokens by tiktoken estimate.");
        using var chat = new OllamaApiClient(atlas.Ollama.Endpoint, model);
        var result = await CanaryExperiment.RunAsync(chat, model, selected, numCtx, ct);

        var report = SetupLine(version, model, OllamaServer.Short(await server.GetDigestAsync(model, ct)), numCtx,
                         $"prompt estimate {estimated} tokens (o200k), loaded context {(await server.GetLoadedContextAsync(model, ct))?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}")
                     + Environment.NewLine + "planted -> reply: " + result + Environment.NewLine;
        Console.Write(report);
        var capture = Path.Combine(LabPaths.CapturesDirectory, $"canary-{Safe(model)}-ctx{numCtx}.txt");
        await File.WriteAllTextAsync(capture, report, ct);
        Console.WriteLine($"Saved {Path.GetRelativePath(LabPaths.RepositoryRoot, capture)}");
        return 0;
    }

    private static async Task<int> ProbeAsync(IServiceProvider services, CancellationToken ct)
    {
        var log = Path.Combine(LabPaths.ChapterCaptures(BaselineLabFolder), BaselineLog.FileName(20));
        if (!File.Exists(log))
            throw new LabUsageException($"No k=20 baseline log at {log}. Run Chapter 2's `baseline --k 5 --k 20` first.");

        var (header, entries) = await BaselineLog.ReadAsync(log, ct);
        if (header?.LoadedContext is not int loadedContext)
            throw new LabUsageException("The baseline log's header has no loaded context (Ollama's /api/ps didn't report one). Rerun the baseline.");

        var probe = services.GetRequiredService<TruncationProbe>();
        var minRatio = services.GetRequiredService<IOptions<TruncationProbeOptions>>().Value.MinRatio;
        Console.WriteLine($"Log: {Path.GetRelativePath(LabPaths.RepositoryRoot, log)}; {header.ChatModel}, loaded context {loadedContext}; " +
                          (minRatio is double r ? Invariant($"calibrated MinRatio {r:0.00}") : "uncalibrated (ceiling test only)"));

        var suspect = 0;
        foreach (var entry in entries)
        {
            var verdict = probe.Check(entry.EstimatedPromptTokens, entry.InputTokenCount, loadedContext);
            if (verdict.Suspect) suspect++;
            Console.WriteLine($"{entry.QuestionId} k={entry.K}: est {entry.EstimatedPromptTokens}, reported {entry.InputTokenCount?.ToString(CultureInfo.InvariantCulture) ?? "-"} -> {(verdict.Suspect ? "SUSPECT" : "ok")} ({verdict.Reason})");
        }
        Console.WriteLine($"{suspect} of {entries.Count} rows suspect.");
        return 0;
    }

    private static async Task<IReadOnlyList<BaselineChunk>> BaselineChunksAsync(IServiceProvider services, CancellationToken ct)
    {
        var documents = await PlainTextExtractor.LoadCorpusAsync(LabPaths.Corpus(null), ct);
        var chunker = services.GetRequiredService<NaiveChunker>();
        return [.. documents.SelectMany(d => chunker.Split(d.DocumentId, d.Text))];
    }

    private static string SetupLine(string version, string model, string? digest, int numCtx, string extra) =>
        $"setup: {Environment.MachineName}, Ollama {version}, {model} ({digest ?? "digest unknown"}), num_ctx {numCtx}, {extra}, {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC";

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static string Safe(string model) => model.Replace(':', '_').Replace('/', '_');

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
