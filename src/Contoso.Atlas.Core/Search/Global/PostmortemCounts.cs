using System.ComponentModel;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Parsing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Core.Search.Global;

/// <summary>Root-cause counts from postmortem metadata (Listing 15.8): the numbers global search may not write.</summary>
public static class PostmortemCounts
{
    public static IReadOnlyDictionary<string, int> RootCauseCounts(
        IEnumerable<Document> documents, int year, IReadOnlySet<string> accessScope) =>
        documents
            .Where(d => d.Id.StartsWith($"DOC-PM-{year}-", StringComparison.Ordinal))
            .Where(d => accessScope.Contains(d.AclGroup))
            .GroupBy(d => d.Metadata.TryGetValue("rootCause", out var c) ? c : "unclassified")
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>The document with its classified root cause in Metadata["rootCause"].</summary>
    public static Document WithRootCause(Document document, string category) =>
        document with { Metadata = new Dictionary<string, string>(document.Metadata) { ["rootCause"] = category } };
}

public sealed record RootCauseDraft(
    [property: Description("certificates-and-credentials, retry-storms, configuration-drift or other")] string Category,
    [property: Description("The sentence from the root cause section that decided the category, copied without changes")] string Quote);

/// <summary>One postmortem's classification; Category is "unclassified" when the reply failed its checks.</summary>
public sealed record RootCauseResult(string DocumentId, string Category, string Quote, string? Failure);

/// <summary>prompts/root-cause@v1.txt as the system message; the postmortem text as the user message.</summary>
public sealed class RootCausePrompt(string template)
{
    public const string FileName = "root-cause@v1.txt";

    public static RootCausePrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, FileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Version { get; } = template.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    public List<ChatMessage> Render(string postmortemText) => [new(ChatRole.System, template), new(ChatRole.User, postmortemText)];
}

/// <summary>
/// Section 15.5's classification: one call per postmortem on the extraction client (atlas-qwen3-8k, num_ctx 8192,
/// thinking off, cached like any other call). The category must be one of the four, and the quote must appear in the
/// postmortem's root-cause section (whitespace-normalized); otherwise the postmortem stays "unclassified".
/// </summary>
public sealed partial class RootCauseClassifier([FromKeyedServices("extraction")] IChatClient chat, RootCausePrompt prompt)
{
    public static readonly IReadOnlyList<string> Categories =
        ["certificates-and-credentials", "retry-storms", "configuration-drift", "other"];

    public const string Unclassified = "unclassified";

    public async Task<RootCauseResult> ClassifyAsync(Document postmortem, CancellationToken ct)
    {
        var response = await chat.GetResponseAsync<RootCauseDraft>(prompt.Render(Text(postmortem)),
            new ChatOptions { MaxOutputTokens = 400 }, cancellationToken: ct);
        if (response.FinishReason == ChatFinishReason.Length || !response.TryGetResult(out var draft) || draft is null)
            return new(postmortem.Id, Unclassified, "", "length-or-unparseable");
        if (!Categories.Contains(draft.Category))
            return new(postmortem.Id, Unclassified, draft.Quote ?? "", $"category '{draft.Category}' isn't in the list");
        if (string.IsNullOrWhiteSpace(draft.Quote) || !Squash(RootCauseSection(postmortem)).Contains(Squash(draft.Quote), StringComparison.Ordinal))
            return new(postmortem.Id, Unclassified, draft.Quote ?? "", "quote isn't in the root cause section");
        return new(postmortem.Id, draft.Category, draft.Quote.Trim(), null);
    }

    /// <summary>The postmortem as the model reads it: title, then each section's heading path and blocks.</summary>
    public static string Text(Document d) =>
        $"{d.Title}\n\n" + string.Join("\n\n", d.Sections.Select(s =>
            (s.HeadingPath.Count > 0 ? string.Join(" > ", s.HeadingPath) + "\n" : "") + string.Join("\n", s.Blocks.Select(b => b.Text))));

    /// <summary>The text of sections whose heading path names the root cause (the whole text when there is none).</summary>
    public static string RootCauseSection(Document d)
    {
        var sections = d.Sections.Where(s => s.HeadingPath.Any(h => h.Contains("Root cause", StringComparison.OrdinalIgnoreCase))).ToList();
        return sections.Count == 0 ? Text(d) : string.Join("\n", sections.SelectMany(s => s.Blocks).Select(b => b.Text));
    }

    private static string Squash(string text) => Whitespace().Replace(text, " ").Trim().TrimEnd('.');

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
