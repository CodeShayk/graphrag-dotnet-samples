using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Core.Resolution;

/// <summary>Thrown when the truncation probe calls a summarization prompt suspect: the reply is discarded, never retried.</summary>
public sealed class SummarizationTruncatedException(string message) : InvalidOperationException(message);

public sealed class DescriptionSummarizer(
    [FromKeyedServices("extraction")] IChatClient chat, SummaryPrompt prompt, TokenCounter counter,
    TruncationProbe probe)
{
    private const int BatchBudget = 4000;
    private const int LoadedContext = 8192;      // atlas-qwen3-8k

    /// <summary>Summarization calls made so far (the lab prints them).</summary>
    public int Calls => _calls;
    private int _calls;

    public async Task<string> SummarizeAsync(
        string name, string type, IReadOnlyList<string> descriptions, CancellationToken ct)
    {
        var distinct = descriptions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count <= 1) return distinct.FirstOrDefault() ?? string.Empty;

        List<List<string>> batches = [[]];
        var used = 0;
        foreach (var d in distinct)
        {
            var tokens = counter.Count(d);
            if (batches[^1].Count > 0 && used + tokens > BatchBudget) { batches.Add([]); used = 0; }
            batches[^1].Add(d);
            used += tokens;
        }

        var partials = new List<string>();
        foreach (var batch in batches)
        {
            var messages = prompt.Render(name, type, batch);       // neutralizes <descriptions> tags in field text
            var response = await chat.GetResponseAsync(messages, cancellationToken: ct);
            Interlocked.Increment(ref _calls);

            // Truncation probe check on the call, as in Listing 7.5. Every batch is sized to fit, so a suspect verdict
            // points at the setup (a model loaded at the wrong context), not the batch: discard the reply and throw.
            var verdict = probe.Check(messages.Sum(m => counter.Count(m.Text)), response.Usage?.InputTokenCount, LoadedContext);
            if (verdict.Suspect)
                throw new SummarizationTruncatedException(
                    $"Summarizing {type} '{name}': the truncation probe flagged the prompt ({verdict.Reason}). " +
                    "Every batch is sized to fit, so check the setup (the model's loaded context) before rerunning.");
            partials.Add(response.Text.Trim());
        }

        return partials.Count == 1 ? partials[0] : await SummarizeAsync(name, type, partials, ct);
    }
}
