using System.Text;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Resolution;

public static partial class EntityNameNormalizer
{
    private static readonly HashSet<string> LegalSuffixes =
        ["inc", "ltd", "llc", "gmbh", "plc", "corp"];

    public static string Normalize(string name, string type)
    {
        var s = name.Trim().Normalize(NormalizationForm.FormC);
        s = CamelBoundary().Replace(s, "$1 $2");     // RouteOptimizer -> Route Optimizer
        s = s.ToLowerInvariant();                     // closest .NET offers to case folding
        var tokens = NonAlphanumeric().Split(s).Where(t => t.Length > 0).ToList();
        if (type == "VENDOR")
            while (tokens.Count > 1 && LegalSuffixes.Contains(tokens[^1]))
                tokens.RemoveAt(tokens.Count - 1);
        return string.Join('-', tokens);
    }

    /// <summary>
    /// Chapter 14: the normalizer's tokens before lowercasing (FormC, camel-case boundaries split, non-alphanumerics
    /// removed), so a caller can match lowercase where Normalize does and keep the original case where it must.
    /// </summary>
    public static IReadOnlyList<string> Tokens(string text)
    {
        var s = CamelBoundary().Replace(text.Trim().Normalize(NormalizationForm.FormC), "$1 $2");
        return [.. NonAlphanumeric().Split(s).Where(t => t.Length > 0)];
    }

    public static string EntityId(string type, string name) =>
        $"{type.ToLowerInvariant()}:{Normalize(name, type)}";

    [GeneratedRegex(@"(\p{Ll})(\p{Lu})")]
    private static partial Regex CamelBoundary();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex NonAlphanumeric();
}
