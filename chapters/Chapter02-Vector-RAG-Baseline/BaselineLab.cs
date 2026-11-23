using System.Globalization;
using Contoso.Atlas.Core.Baseline;
using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter02;

/// <summary>The lab's two commands: <c>baseline --k N [--k M ...]</c> and <c>summarize</c>.</summary>
public static class BaselineLab
{
    private static readonly Dictionary<string, IReadOnlySet<string>> Commands = new()
    {
        ["baseline"] = new HashSet<string> { "k" },
        ["summarize"] = new HashSet<string>(),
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
                "baseline" => await BaselineAsync(services, parsed.Ints("k"), ct),
                _ => await SummarizeAsync(ct),
            };
        }
        catch (LabUsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            PrintHelp();
            return 2;
        }
        catch (OptionsValidationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static void PrintHelp() => Console.WriteLine("""
        Chapter 2 lab: the vector-RAG baseline

        Commands:
          baseline --k <n> [--k <n> ...]   Embed atlas-corpus v1.0 once, run the seven signature questions at each k
                                           (all questions at the first k before any at the next), and write one
                                           baseline log per k to captures/baseline-k<n>.jsonl. Needs Ollama with the
                                           chat and embedding models from appsettings.json.
          summarize                        Read the baseline logs in captures/ and flag entries the model may not
                                           have read in full (seen ratio below 0.8 or no reported count).
        """);

    private static async Task<int> BaselineAsync(IServiceProvider services, IReadOnlyList<int> ks, CancellationToken ct)
    {
        if (ks.Count == 0) throw new LabUsageException("Give at least one --k value, for example --k 5 --k 20.");

        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        using var server = new OllamaServer(atlas.Ollama.Endpoint);
        var version = await server.EnsureReachableAsync(ct);
        await server.EnsureModelInstalledAsync(atlas.Models.Chat, ct);
        await server.EnsureModelInstalledAsync(atlas.Models.Embedding, ct);

        Console.WriteLine($"Ollama {version} at {atlas.Ollama.Endpoint}; chat {atlas.Models.Chat}, embedding {atlas.Models.Embedding}");
        Console.WriteLine("First contact:");
        await FirstContact.FirstContactAsync(services.GetRequiredService<IChatClient>(), ct);
        Console.WriteLine();

        var corpus = LabPaths.Corpus(null);
        var documents = await PlainTextExtractor.LoadCorpusAsync(corpus, ct);
        var chunker = services.GetRequiredService<NaiveChunker>();
        var chunks = documents.SelectMany(d => chunker.Split(d.DocumentId, d.Text)).ToList();
        Console.WriteLine($"Documents: {documents.Count}. Chunks: {chunks.Count} ({atlas.Chunking.Size} tokens, {atlas.Chunking.Overlap} overlap).");

        await services.GetRequiredService<BaselineIndexer>().IndexAsync(chunks, ct);
        Console.WriteLine($"Embedded {chunks.Count} chunks in {(chunks.Count + 31) / 32} batches of up to 32.");

        var rag = services.GetRequiredService<BaselineRag>();
        var started = DateTimeOffset.UtcNow;
        foreach (var k in ks)
        {
            var entries = new List<BaselineLogEntry>();
            foreach (var (id, question) in SignatureQuestions.All)
            {
                var entry = await rag.AskAsync(id, question, k, ct);
                entries.Add(entry);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{id} k={k}: docs={entry.Retrieved.Select(r => r.DocumentId).Distinct().Count()} est={entry.EstimatedPromptTokens} " +
                    $"in={entry.InputTokenCount?.ToString(CultureInfo.InvariantCulture) ?? "-"} out={entry.OutputTokenCount?.ToString(CultureInfo.InvariantCulture) ?? "-"} " +
                    $"cited={entry.CitedIds.Count} unsupplied={entry.UnsuppliedCitations.Count} {entry.LatencyMs} ms"));
            }

            // Read the loaded context while the chat model is still resident (the value `ollama ps` shows).
            var header = new BaselineLogHeader(
                atlas.Models.Chat, OllamaServer.Short(await server.GetDigestAsync(atlas.Models.Chat, ct)),
                atlas.Models.Embedding, OllamaServer.Short(await server.GetDigestAsync(atlas.Models.Embedding, ct)),
                version, await server.GetLoadedContextAsync(atlas.Models.Chat, ct),
                Temperature: 0f, Seed: null,
                Tokenizer: "o200k (TiktokenTokenizer.CreateForModel(\"gpt-4o\"))",
                Machine: Environment.MachineName,
                CorpusVersion: Path.GetFileName(corpus.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                atlas.Chunking.Size, atlas.Chunking.Overlap, k, started);

            var path = Path.Combine(LabPaths.CapturesDirectory, BaselineLog.FileName(k));
            await BaselineLog.WriteAsync(path, header, entries, ct);
            Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)} (loaded context {header.LoadedContext?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).");
        }
        return 0;
    }

    private static async Task<int> SummarizeAsync(CancellationToken ct)
    {
        var logs = Directory.GetFiles(LabPaths.CapturesDirectory, "baseline-k*.jsonl").Order(StringComparer.Ordinal).ToList();
        if (logs.Count == 0)
            throw new LabUsageException("No baseline logs in captures/. Run `baseline --k 5 --k 20` first.");

        Console.WriteLine($"{"Q",-4}{"k",4}{"docs",6}{"seen",8}  {"flag",-20}{"unsupplied",10}");
        foreach (var log in logs)
        {
            var (header, entries) = await BaselineLog.ReadAsync(log, ct);
            if (header is not null)
                Console.WriteLine($"# {Path.GetFileName(log)}: {header.ChatModel} ({header.ChatModelDigest}), loaded context {header.LoadedContext?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, {header.CorpusVersion}, {header.Machine}");
            foreach (var row in entries.Select(BaselineLogSummary.Summarize))
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{row.QuestionId,-4}{row.K,4}{row.DistinctDocuments,6}{(row.SeenRatio is double r ? r.ToString("0.00", CultureInfo.InvariantCulture) : "-"),8}  " +
                    $"{(row.PossiblyTruncated ? "possibly truncated" : "ok"),-20}{row.UnsuppliedCitations,10}"));
            }
        }
        return 0;
    }
}
