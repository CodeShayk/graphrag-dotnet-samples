using System.Text;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Search.Hybrid;

/// <summary>
/// Listing 17.2: the keyword leg's query, built in code from the question's identifiers (matched against the corpus's
/// id forms) and plain words. Identifiers go in upper case as quoted phrases; words go in lower case, so a question
/// containing "AND" can't become a Boolean expression.
/// </summary>
public static partial class KeywordQuery
{
    [GeneratedRegex(@"\b(?:ADR-\d{4}|PM-\d{4}-\d{3}|RB-[a-z0-9-]+|WIKI-\d{4}|HO-\d{4}-W\d{1,2}|CTR-[A-Z]+-\d{4})\b",
        RegexOptions.IgnoreCase)]
    public static partial Regex Identifier();

    [GeneratedRegex(@"[\p{L}\p{N}]{3,}")]
    private static partial Regex Word();

    private const string LuceneSpecial = "+-&|!(){}[]^\"~*?:\\/";

    public static IReadOnlyList<string> Identifiers(string question) =>
        Identifier().Matches(question).Select(m => m.Value.ToUpperInvariant()).Distinct().ToList();

    public static IReadOnlyList<string> Terms(string question) =>
        Word().Matches(Identifier().Replace(question, " "))
              .Select(m => m.Value.ToLowerInvariant()).Distinct().ToList();

    public static string EscapeLucene(string text)
    {
        var sb = new StringBuilder(text.Length * 2);
        foreach (var c in text)
        {
            if (LuceneSpecial.Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string ForLucene(string question) => string.Join(' ',
        Identifiers(question).Select(id => $"\"{EscapeLucene(id)}\"")
            .Concat(Terms(question).Select(EscapeLucene)));

    public static string ForWebSearch(string question) => string.Join(" or ",
        Identifiers(question).Select(id => $"\"{id}\"").Concat(Terms(question)));

    public static string IdentifiersForWebSearch(string question) => string.Join(" or ",
        Identifiers(question).Select(id => $"\"{id}\""));
}
