using Contoso.Atlas.Core.Chunking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Labs.Chapter06;

public sealed record MismatchRow(string UnitId, int TiktokenTokens, long QwenTokens, double Ratio);

public sealed class MismatchLab(
    [FromKeyedServices("extraction-uncached")] IChatClient chat, TokenCounter counter)
{
    // One output token: we want the prompt count, not an answer.
    private static readonly ChatOptions Probe = new() { MaxOutputTokens = 1 };

    public async Task<List<MismatchRow>> RunAsync(
        IReadOnlyList<TextUnit> sample, CancellationToken ct)
    {
        long overhead = await ReportedAsync("ok", ct) - counter.Count("ok");

        var rows = new List<MismatchRow>(sample.Count);
        foreach (var unit in sample)
        {
            long qwenTokens = await ReportedAsync(unit.Text, ct) - overhead;
            rows.Add(new MismatchRow(unit.Id, unit.TokenCount, qwenTokens,
                                     (double)qwenTokens / unit.TokenCount));
        }
        return rows;
    }

    private async Task<long> ReportedAsync(string text, CancellationToken ct)
    {
        ChatResponse response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, text)], Probe, ct);
        return response.Usage?.InputTokenCount
            ?? throw new InvalidOperationException("The model reported no prompt token count.");
    }
}
