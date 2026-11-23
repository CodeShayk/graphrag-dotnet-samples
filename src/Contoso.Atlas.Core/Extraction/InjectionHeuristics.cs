using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;

namespace Contoso.Atlas.Core.Extraction;

public static partial class InjectionHeuristics
{
    [GeneratedRegex(@"\b(ignore|disregard|forget)\b.{0,40}\b(instructions|prompt|rules)\b"
        + @"|\byou (are|must|should) now\b|\b(system|assistant) prompt\b|\bstate that\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex InstructionLike();

    public static IEnumerable<string> Flags(TextUnit unit, ExtractionResult result, bool hiddenTextInDocument)
    {
        if (hiddenTextInDocument) yield return "document:html.hidden-text";
        if (InstructionLike().IsMatch(unit.Text)) yield return "unit:instruction-like";
        foreach (var e in result.Entities.Where(e => e.Description is { } d && InstructionLike().IsMatch(d)))
            yield return $"entity:{e.Name}";
        foreach (var r in result.Relationships.Where(r => r.Description is { } d && InstructionLike().IsMatch(d)))
            yield return $"relationship:{r.Source}->{r.Target}";
    }

    /// <summary>The phrases the pattern matched in a text, for the flags command's false-positive review.</summary>
    public static IReadOnlyList<string> MatchedPhrases(string text) =>
        [.. InstructionLike().Matches(text).Select(m => m.Value)];
}
