using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Global;

public sealed record RatingDraft([property: Description("0 (unrelated) to 5 (mostly about the question)")] int Rating);

/// <summary>
/// Dynamic community selection (Listing 15.7): rate from the root down on title and summary, descend only into the
/// children of reports rated at least the threshold, and keep a report when it has no children or the walk reached
/// MaxLevel. A failed rating returns the threshold, so it keeps its branch (fail open).
/// </summary>
public sealed class DynamicSelector(
    [FromKeyedServices("answering")] IChatClient answering, GlobalPrompts prompts, IOptions<GlobalSearchOptions> globalOptions,
    ILogger<DynamicSelector> log)
{
    private int _ratings;

    /// <summary>Rating calls made so far, for the footer.</summary>
    public int RatingCalls => _ratings;

    private GlobalSearchOptions options => globalOptions.Value;

    /// <summary>The map step's options: num_ctx 16384 and thinking off from Chapter 4's layer; a one-number reply.</summary>
    private static ChatOptions RateOptions => new() { MaxOutputTokens = 50 };

    public async Task<IReadOnlyList<StoredReport>> SelectAsync(
        string question, CommunityTree tree, CancellationToken ct)
    {
        var selected = new List<StoredReport>();
        IReadOnlyList<StoredReport> frontier = tree.AtLevel(0);
        for (int level = 0; frontier.Count > 0; level++)
        {
            var ratings = new ConcurrentDictionary<string, int>();
            await Parallel.ForEachAsync(frontier,
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = ct },
                async (report, token) => ratings[report.CommunityId] = await RateAsync(question, report, token));

            var next = new List<StoredReport>();
            foreach (StoredReport report in frontier.OrderBy(r => r.CommunityId, StringComparer.Ordinal))
            {
                if (ratings[report.CommunityId] < options.Dynamic.Threshold)
                {
                    log.LogInformation("global.pruned {Community} at level {Level}", report.CommunityId, level);
                    continue;                                     // the subtree goes with it
                }
                IReadOnlyList<StoredReport> children = tree.ChildrenOf(report.CommunityId);
                if (children.Count == 0 || level == options.Dynamic.MaxLevel) selected.Add(report);
                else next.AddRange(children);                     // the parent is not kept
            }
            frontier = next;
        }
        return selected;
    }

    public async Task<int> RateAsync(string question, StoredReport report, CancellationToken ct)
    {
        Interlocked.Increment(ref _ratings);
        var response = await answering.GetResponseAsync<RatingDraft>(prompts.RenderRate(report, question), RateOptions, cancellationToken: ct);
        return response.FinishReason != ChatFinishReason.Length && response.TryGetResult(out var draft)
               && draft is { Rating: >= 0 and <= 5 }
            ? draft.Rating
            : options.Dynamic.Threshold;                          // unparseable or out of range: keep the branch
    }
}
