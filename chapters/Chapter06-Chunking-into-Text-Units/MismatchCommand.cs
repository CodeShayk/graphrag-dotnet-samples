using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter06;

public sealed record RatioSummary(string Type, int Units, double Min, double Median, double Max);

/// <summary>The mismatch command around MismatchLab (Listing 6.3): sample, probe twice, measure, summarize by type.</summary>
public static class MismatchCommand
{
    public static IReadOnlyList<RatioSummary> Summarize(IReadOnlyList<(string Type, MismatchRow Row)> rows) =>
        [.. rows.GroupBy(r => r.Type).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => Summary(g.Key, [.. g.Select(r => r.Row.Ratio)]))
            .Append(Summary("All", [.. rows.Select(r => r.Row.Ratio)]))];

    private static RatioSummary Summary(string type, List<double> ratios)
    {
        ratios.Sort();
        var median = ratios.Count % 2 == 1 ? ratios[ratios.Count / 2] : (ratios[ratios.Count / 2 - 1] + ratios[ratios.Count / 2]) / 2;
        return new RatioSummary(type, ratios.Count, ratios[0], median, ratios[^1]);
    }

    public static async Task<int> RunAsync(IServiceProvider services, string corpus, int sampleSize, int seed, CancellationToken ct)
    {
        var settings = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction");   // validates
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        using (var server = new OllamaServer(atlas.Ollama.Endpoint))
        {
            await server.EnsureReachableAsync(ct);
            await server.EnsureModelInstalledAsync(settings.Model, ct);
        }

        var chunker = services.GetRequiredService<StructureAwareChunker>();
        var (run, units) = await LabUnits.ChunkCorpusAsync(corpus, chunker, ct);
        var sample = LabUnits.Sample(units, sampleSize, seed);
        var setup = $"atlas-dev-01 or your machine ({Environment.MachineName}) · {settings.Model} (digest {settings.Digest}) · num_ctx {settings.NumCtx} · " +
                    $"{run.Report.Corpus} sample corpus · {StructureAwareChunker.Version} {atlas.Chunking.Size}/{atlas.Chunking.Overlap} · " +
                    $"{sample.Count} units, seed {seed} · {DateTimeOffset.Now:yyyy-MM-dd}";
        Console.WriteLine(setup);
        if (sample.Count < sampleSize)
            Console.WriteLine($"The sample corpus has only {units.Count} units, so the sample holds {sample.Count}.");

        // Pitfall: if Ollama reused a cached prompt prefix, the second count would be lower.
        var chat = services.GetRequiredKeyedService<IChatClient>("extraction-uncached");
        var probe = new ChatOptions { MaxOutputTokens = 1 };
        var first = (await chat.GetResponseAsync("ok", probe, ct)).Usage?.InputTokenCount;
        var second = (await chat.GetResponseAsync("ok", probe, ct)).Usage?.InputTokenCount;
        Console.WriteLine($"Probe \"ok\": {first} then {second} prompt tokens" +
                          (first == second ? " (no prefix reuse seen)." : ". They differ: measure each unit after a fresh load (keep_alive 0)."));

        var rows = await services.GetRequiredService<MismatchLab>().RunAsync(sample, ct);
        var typed = rows.Select((r, i) => (LabCorpus.TypeOf(sample[i].DocumentId), r)).ToList();

        Console.WriteLine();
        Console.WriteLine($"{"Type",-13} {"Units",5} {"Min",6} {"Median",7} {"Max",6}");
        var summaries = Summarize(typed);
        foreach (var s in summaries)
            Console.WriteLine($"{s.Type,-13} {s.Units,5} {s.Min,6:F2} {s.Median,7:F2} {s.Max,6:F2}");
        var all = summaries[^1];
        Console.WriteLine();
        Console.WriteLine($"Budget factor for Chapter 7: {all.Max:F2} plus 10-20% = {all.Max * 1.1:F2} to {all.Max * 1.2:F2}.");
        Console.WriteLine($"Chapter 2's MinSeenRatio floor (0.8 guessed): replace with about {all.Min - 0.05:F2} (smallest ratio less slack).");

        var path = Path.Combine(LabPaths.CapturesDirectory, $"mismatch-{sample.Count}-seed{seed}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            setup,
            probe = new { first, second },
            summaries,
            rows = typed.Select(t => new { type = t.Item1, t.r.UnitId, t.r.TiktokenTokens, t.r.QwenTokens, t.r.Ratio }),
        }, LabCorpus.Json), ct);
        Console.WriteLine($"Rows: {Path.GetRelativePath(LabPaths.RepositoryRoot, path).Replace('\\', '/')}");
        return 0;
    }
}
