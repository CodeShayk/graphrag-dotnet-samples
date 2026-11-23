using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Microsoft.ML.Tokenizers;

namespace Contoso.Atlas.Core.Baseline;

/// <summary>
/// The vector baseline's question path: embed the question, retrieve the top k chunks, assemble the
/// baseline-answer@v1 prompt, answer, and check that every cited chunk id was in the prompt.
/// </summary>
/// <param name="template">The text of prompts/baseline-answer@v1.txt, with {{excerpts}} and {{question}} placeholders.</param>
public sealed partial class BaselineRag(
    VectorStore store,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IChatClient chat,
    Tokenizer tokenizer,
    string template)
{
    public async Task<BaselineLogEntry> AskAsync(string questionId, string question, int k, CancellationToken ct)
    {
        var collection = store.GetCollection<string, ChunkRecord>("chunks");
        ReadOnlyMemory<float> queryVector =
            await embedder.GenerateVectorAsync("search_query: " + question, cancellationToken: ct);

        var hits = new List<VectorSearchResult<ChunkRecord>>();
        await foreach (var hit in collection.SearchAsync(queryVector, top: k, cancellationToken: ct))
            hits.Add(hit);

        string excerpts = string.Join("\n\n", hits.Select(h => $"[{h.Record.Id}]\n{h.Record.Text}"));
        string prompt = template.Replace("{{excerpts}}", excerpts).Replace("{{question}}", question);
        int estimatedPromptTokens = tokenizer.CountTokens(prompt);

        var options = new ChatOptions { Temperature = 0f };
        options.AdditionalProperties ??= [];
        options.AdditionalProperties["think"] = false;     // qwen3's hybrid thinking off (Section 3.3)
        options.AdditionalProperties["num_ctx"] = 16384;   // must equal atlas-qwen3-16k's Modelfile value

        var stopwatch = Stopwatch.StartNew();
        ChatResponse response = await chat.GetResponseAsync(prompt, options, ct);
        stopwatch.Stop();

        var supplied = hits.Select(h => h.Record.Id).ToHashSet(StringComparer.Ordinal);
        var cited = CitationPattern().Matches(response.Text)
            .Select(m => m.Groups["id"].Value).Distinct().ToList();
        var unsupplied = cited.Where(id => !supplied.Contains(id)).ToList();

        return new BaselineLogEntry(questionId, k, question,
            hits.Select(h => new RetrievedChunk(h.Record.Id, h.Record.DocumentId, h.Score)).ToList(),
            estimatedPromptTokens, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount,
            stopwatch.ElapsedMilliseconds, response.Text, cited, unsupplied);
    }

    [GeneratedRegex(@"(?<id>DOC-[A-Za-z0-9-]+#\d+)")]
    private static partial Regex CitationPattern();

    /// <summary>The citation ids the check finds in <paramref name="answer"/>, for tests and log readers.</summary>
    public static IReadOnlyList<string> FindCitations(string answer) =>
        [.. CitationPattern().Matches(answer).Select(m => m.Groups["id"].Value).Distinct()];
}
