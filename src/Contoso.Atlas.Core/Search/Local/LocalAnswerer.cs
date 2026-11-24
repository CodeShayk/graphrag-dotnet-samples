using System.Globalization;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Local;

/// <summary>
/// A prompt file with {{asOf}}, {{context}} and {{question}} placeholders, rendered as one user message. The as-of
/// date is the index's (Atlas:Search:AsOf, 2026-03-02), never the machine clock.
/// </summary>
public class AnswerPrompt(string template, DateOnly asOf)
{
    public string Template => template;

    /// <summary>"local-answer@v1", from the "prompt: …" line.</summary>
    public string Version { get; } = template.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    protected static string ReadFile(string promptsDirectory, string fileName) =>
        File.ReadAllText(Path.Combine(promptsDirectory, fileName)).ReplaceLineEndings("\n").TrimEnd('\n');

    public string Fill(string context, string question, IReadOnlyDictionary<string, string>? extra = null)
    {
        var text = template.Replace("{{asOf}}", asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{{question}}", question.Trim(), StringComparison.Ordinal);
        foreach (var (key, value) in extra ?? new Dictionary<string, string>())
            text = text.Replace("{{" + key + "}}", value, StringComparison.Ordinal);
        return text.Replace("{{context}}", context, StringComparison.Ordinal);   // last: data never fills a placeholder
    }

    /// <summary>P in Section 14.3's formula: the template and the question without any context rows, in tiktoken tokens.</summary>
    public int FixedTokens(TokenCounter tokens, string question, IReadOnlyDictionary<string, string>? extra = null) =>
        tokens.Count(Fill("", question, extra));
}

/// <summary>prompts/local-answer@v1.txt (Listing 14.7).</summary>
public sealed class LocalPrompt(string template, DateOnly asOf) : AnswerPrompt(template, asOf)
{
    public const string FileName = "local-answer@v1.txt";

    public static LocalPrompt Load(string promptsDirectory, DateOnly asOf) => new(ReadFile(promptsDirectory, FileName), asOf);

    /// <summary>The filled prompt as one user message; the context's &lt;context&gt; tags were neutralized when it was built.</summary>
    public List<ChatMessage> Render(string question, LocalContext context) =>
        [new(ChatRole.User, Fill(context.Text, question))];
}

/// <summary>A local-search answer: the displayed text, resolved citations, invented handles and what was searched.</summary>
public sealed record LocalAnswer(string Text, IReadOnlyList<Citation> Citations, IReadOnlyList<string> Unsupplied, LocalSearched Searched)
{
    public const string RefusalLine = "not found in the indexed documents";

    /// <summary>Set when the truncation probe found the call suspect: the caller rebuilds once at three-quarters of the budget.</summary>
    public string? RetryReason { get; init; }

    public bool NotFoundAnswer { get; init; }

    public long? InputTokenCount { get; init; }

    public int EstimatedTokens { get; init; }

    public static LocalAnswer Retry(string reason) => new("", [], [], LocalSearched.Empty) { RetryReason = reason };

    public static LocalAnswer NotFound(LocalSearched searched, IReadOnlyList<string> unsupplied) =>
        new(RefusalLine, [], unsupplied, searched) { NotFoundAnswer = true };

    /// <summary>The refusal after the rebuild was suspect too: better a refusal than an answer from half a context.</summary>
    public static LocalAnswer Refused(LocalSearched searched, string reason) =>
        new($"{RefusalLine} (the prompt may have been truncated: {reason})", [], [], searched) { NotFoundAnswer = true };
}

public sealed partial class LocalAnswerer(
    [FromKeyedServices("answering")] IChatClient chat,   // atlas-qwen3-16k: num_ctx 16384, think off (Chapter 4)
    TruncationProbe probe, TokenCounter tokens, LocalPrompt prompt, IOptions<AtlasOptions> options)
{
    private const int LoadedContext = 16384;
    private const string Refusal = "not found in the indexed documents";

    public async Task<LocalAnswer> AnswerAsync(string question, LocalContext context, CancellationToken ct)
    {
        List<ChatMessage> messages = prompt.Render(question, context);   // <context> tags neutralized
        int estimate = tokens.Count(string.Concat(messages.Select(m => m.Text)));
        ChatResponse response = await chat.GetResponseAsync(messages,
            new ChatOptions { MaxOutputTokens = options.Value.Search.Local.AnswerReserveTokens }, ct);

        ProbeVerdict verdict = probe.Check(estimate, response.Usage?.InputTokenCount, LoadedContext);
        if (verdict.Suspect) return LocalAnswer.Retry(verdict.Reason);   // caller rebuilds at 3/4 budget, once

        var cited = new List<Citation>();
        var unsupplied = new List<string>();
        foreach (string h in Handle().Matches(response.Text).Select(m => m.Groups["h"].Value).Distinct())
        {
            IReadOnlyList<TextUnitRef> units = context.UnitsFor(h);      // S: itself; R: its provenance
            if (units.Count == 0) { unsupplied.Add(h); continue; }
            cited.AddRange(units.Select(u => new Citation(h, u.DocumentId, u.SectionPaths, u.FirstPage, u.LastPage)));
        }

        if (response.Text.Trim() != Refusal && cited.Count == 0)
            return LocalAnswer.NotFound(context.Searched, unsupplied) with { InputTokenCount = response.Usage?.InputTokenCount, EstimatedTokens = estimate };
        string shown = Handle().Replace(response.Text,
            m => unsupplied.Contains(m.Groups["h"].Value) ? "[unsupported]" : m.Value);   // flag invented handles
        return new LocalAnswer(shown, [.. cited.Distinct()], unsupplied, context.Searched)
        {
            InputTokenCount = response.Usage?.InputTokenCount, EstimatedTokens = estimate,
            NotFoundAnswer = response.Text.Trim() == Refusal,
        };
    }

    /// <summary>
    /// Chapter 17: the citations an already-generated answer resolves to (the ask service's single call, or Chapter
    /// 19's stream), and the handles the context never supplied.
    /// </summary>
    public static (IReadOnlyList<Citation> Citations, IReadOnlyList<string> Unsupplied) Resolve(string text, LocalContext context)
    {
        var cited = new List<Citation>();
        var unsupplied = new List<string>();
        foreach (string h in Handle().Matches(text).Select(m => m.Groups["h"].Value).Distinct())
        {
            IReadOnlyList<TextUnitRef> units = context.UnitsFor(h);
            if (units.Count == 0) { unsupplied.Add(h); continue; }
            cited.AddRange(units.Select(u => new Citation(h, u.DocumentId, u.SectionPaths, u.FirstPage, u.LastPage)));
        }
        return ([.. cited.Distinct()], unsupplied);
    }

    [GeneratedRegex(@"\[(?<h>[SR]\d+)\]")] private static partial Regex Handle();
}
