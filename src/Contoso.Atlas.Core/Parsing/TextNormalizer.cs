using System.Text;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Parsing;

public static partial class TextNormalizer
{
    private static readonly (string Ligature, string Expansion)[] Ligatures =
        [("ﬀ", "ff"), ("ﬁ", "fi"), ("ﬂ", "fl"), ("ﬃ", "ffi"),
         ("ﬄ", "ffl"), ("ﬅ", "st"), ("ﬆ", "st")];

    public static string Normalize(string text, SourceFormat format, string documentText = "")
    {
        var result = text.ReplaceLineEndings("\n").Normalize(NormalizationForm.FormC);
        foreach (var (ligature, expansion) in Ligatures)
            result = result.Replace(ligature, expansion, StringComparison.Ordinal);
        return format == SourceFormat.Pdf ? RejoinHyphens(result, documentText) : result;
    }

    private static string RejoinHyphens(string text, string documentText) =>
        HyphenBreak().Replace(text, m =>
        {
            var (a, b) = (m.Groups["a"].Value, m.Groups["b"].Value);
            return Regex.IsMatch(documentText, $@"\b{Regex.Escape(a + b)}\b", RegexOptions.IgnoreCase)
                ? a + b
                : $"{a}-{b}";
        });

    [GeneratedRegex(@"(?<a>\p{Ll}+)-\n(?<b>\p{Ll}+)")]
    private static partial Regex HyphenBreak();

    /// <summary>
    /// Normalizes every heading and block of a document in the fixed order. The hyphen rule needs evidence from the
    /// whole document, so the section overload builds that text once (line endings, NFC and ligatures applied).
    /// </summary>
    public static IReadOnlyList<Section> Normalize(IReadOnlyList<Section> sections, SourceFormat format)
    {
        var documentText = format == SourceFormat.Pdf
            ? string.Join("\n", sections.SelectMany(s => s.HeadingPath.Concat(s.Blocks.Select(b => b.Text)))
                .Select(t => Normalize(t, SourceFormat.PlainText)))
            : "";

        return [.. sections.Select(s => new Section(
            [.. s.HeadingPath.Select(h => Normalize(h, format, documentText))],
            [.. s.Blocks.Select(b => b with { Text = Normalize(b.Text, format, documentText) })]))];
    }
}
