using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Resolution;

/// <summary>One side of an adjudication: the entity's name, type, a description and its dated source documents.</summary>
public sealed record EntityRecord(string Name, string Type, string Description, string Sources);

/// <summary>Renders prompts/adjudication@v1.txt. Field text can't open or close a record tag.</summary>
public sealed partial class AdjudicationPrompt(string template)
{
    public static AdjudicationPrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, "adjudication@v1.txt")).ReplaceLineEndings("\n").TrimEnd('\n'));

    public List<ChatMessage> Render(EntityRecord a, EntityRecord b) =>
    [
        new(ChatRole.User, template
            .Replace("{{a.name}}", Neutralize(a.Name), StringComparison.Ordinal)
            .Replace("{{a.type}}", Neutralize(a.Type), StringComparison.Ordinal)
            .Replace("{{a.description}}", Neutralize(a.Description), StringComparison.Ordinal)
            .Replace("{{a.sources}}", Neutralize(a.Sources), StringComparison.Ordinal)
            .Replace("{{b.name}}", Neutralize(b.Name), StringComparison.Ordinal)
            .Replace("{{b.type}}", Neutralize(b.Type), StringComparison.Ordinal)
            .Replace("{{b.description}}", Neutralize(b.Description), StringComparison.Ordinal)
            .Replace("{{b.sources}}", Neutralize(b.Sources), StringComparison.Ordinal)),
    ];

    // "<record ...>" and "</record>" in extracted text become "[record ...]" and "[/record]".
    public static string Neutralize(string text) =>
        RecordTag().Replace(text.ReplaceLineEndings(" "), m => "[" + m.Groups[1].Value + "]");

    [GeneratedRegex(@"<(/?\s*record\b[^>]*)>", RegexOptions.IgnoreCase)]
    private static partial Regex RecordTag();
}

/// <summary>Renders prompts/summarize-descriptions@v1.txt. Description text can't open or close the descriptions tag.</summary>
public sealed partial class SummaryPrompt(string template)
{
    public static SummaryPrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, "summarize-descriptions@v1.txt")).ReplaceLineEndings("\n").TrimEnd('\n'));

    public List<ChatMessage> Render(string name, string type, IReadOnlyList<string> descriptions) =>
    [
        new(ChatRole.User, template
            .Replace("{{name}}", Neutralize(name), StringComparison.Ordinal)
            .Replace("{{type}}", Neutralize(type), StringComparison.Ordinal)
            .Replace("{{descriptions}}", string.Join('\n', descriptions.Select(d => "- " + Neutralize(d))), StringComparison.Ordinal)),
    ];

    public static string Neutralize(string text) =>
        DescriptionsTag().Replace(text.ReplaceLineEndings(" "), m => "[" + m.Groups[1].Value + "]");

    [GeneratedRegex(@"<(/?\s*descriptions\s*)>", RegexOptions.IgnoreCase)]
    private static partial Regex DescriptionsTag();
}
