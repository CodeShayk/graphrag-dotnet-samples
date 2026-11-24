using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Search.Query;

/// <summary>
/// Section 17.4's guard for model-written SQL. It checks three things: the statement starts with SELECT, it contains
/// no ';', and every relation it reads after FROM or JOIN is a whitelisted Atlas table. Two refinements keep the
/// table check honest: a comment (which could hide a name) and SELECT … INTO (which writes) are rejected, and a
/// function in a FROM clause (generate_series, pg_sleep, dblink) isn't a whitelisted table. A FROM inside a function's
/// parentheses, such as extract(year FROM source_date), reads no table. The guard catches mistakes; it isn't a parser
/// and it isn't the security boundary, which is the atlas_query role (Listing 17.7).
/// </summary>
public static partial class QueryGuard
{
    /// <summary>The tables Listing 17.7 grants SELECT on.</summary>
    public static IReadOnlySet<string> Tables { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "documents", "text_units", "entities", "mentions", "relationships",
        "communities", "community_members", "community_reports",
    };

    // Words that end a FROM list or may precede '(' without being a function call.
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "from", "where", "join", "inner", "left", "right", "full", "outer", "cross", "natural", "on", "using",
        "group", "order", "by", "having", "limit", "offset", "union", "intersect", "except", "all", "distinct", "as",
        "and", "or", "not", "in", "exists", "any", "some", "case", "when", "then", "else", "end", "lateral", "only",
        "fetch", "window", "for", "with", "values", "filter", "over", "into", "is", "null", "between", "like", "ilike",
    };

    public static bool IsAllowed(string? sql, [NotNullWhen(false)] out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(sql)) { reason = "empty query"; return false; }
        var text = sql.Trim();
        if (!StartsWithSelect().IsMatch(text)) { reason = "not a SELECT statement"; return false; }
        if (text.Contains(';')) { reason = "contains ';'"; return false; }
        if (text.Contains("--", StringComparison.Ordinal) || text.Contains("/*", StringComparison.Ordinal))
        { reason = "contains a comment"; return false; }

        var tokens = Token().Matches(StringLiteral().Replace(text, "''")).Select(m => m.Value).ToList();
        if (tokens.Any(t => t.Equals("into", StringComparison.OrdinalIgnoreCase)))
        { reason = "SELECT … INTO writes a table"; return false; }

        // One level per parenthesis: whether it is a function call's, and whether a FROM list is open at that level.
        var levels = new Stack<Level>();
        levels.Push(new Level(false));
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t == "(")
            {
                levels.Push(new Level(i > 0 && IsIdentifier(tokens[i - 1]) && !Keywords.Contains(tokens[i - 1])));
                continue;
            }
            if (t == ")") { if (levels.Count > 1) levels.Pop(); continue; }
            var level = levels.Peek();
            if (level.Call) continue;                         // extract(year FROM x) reads no table

            if (t.Equals("from", StringComparison.OrdinalIgnoreCase) || t.Equals("join", StringComparison.OrdinalIgnoreCase)
                || t == "," && level.FromList)
            {
                if (!CheckRelation(tokens, ref i, out reason)) return false;
                level.FromList = true;
            }
            else if (FromListEnds.Contains(t)) level.FromList = false;
        }
        return true;
    }

    private sealed class Level(bool call)
    {
        public bool Call { get; } = call;
        public bool FromList { get; set; }
    }

    private static readonly HashSet<string> FromListEnds = new(StringComparer.OrdinalIgnoreCase)
    {
        "where", "group", "order", "having", "limit", "offset", "fetch", "window", "union", "intersect", "except", "select",
    };

    // tokens[i] is FROM, JOIN or ','; the relation follows. A subquery's own FROM is checked when the walk reaches it.
    private static bool CheckRelation(List<string> tokens, ref int i, [NotNullWhen(false)] out string? reason)
    {
        reason = null;
        int j = i + 1;
        while (j < tokens.Count && (tokens[j].Equals("lateral", StringComparison.OrdinalIgnoreCase)
                                    || tokens[j].Equals("only", StringComparison.OrdinalIgnoreCase))) j++;
        if (j >= tokens.Count) { reason = "a FROM or JOIN without a table"; return false; }
        if (tokens[j] == "(") { i = j - 1; return true; }    // a subquery: the walk enters it
        var name = tokens[j];
        if (!IsIdentifier(name)) { reason = $"'{name}' is not a table name"; return false; }
        if (j + 1 < tokens.Count && tokens[j + 1] == "(") { reason = $"reads from a function ({name})"; return false; }
        var table = name.Replace("\"", "", StringComparison.Ordinal).ToLowerInvariant();
        if (table.StartsWith("public.", StringComparison.Ordinal)) table = table["public.".Length..];
        if (!Tables.Contains(table)) { reason = $"table '{name}' is not whitelisted"; return false; }
        i = j;
        return true;
    }

    private static bool IsIdentifier(string token) => IdentifierToken().IsMatch(token);

    [GeneratedRegex(@"^SELECT\b", RegexOptions.IgnoreCase)] private static partial Regex StartsWithSelect();
    [GeneratedRegex(@"'(?:[^']|'')*'")] private static partial Regex StringLiteral();
    [GeneratedRegex(@"""[^""]*""(?:\.""[^""]*""|\.[A-Za-z_][\w$]*)*|[A-Za-z_][\w$]*(?:\.(?:[A-Za-z_][\w$]*|""[^""]*""))*|@\w+|::|[(),]|[^\s\w(),]+|\d+(?:\.\d+)?")]
    private static partial Regex Token();
    [GeneratedRegex(@"^(?:""[^""]*""|[A-Za-z_][\w$]*)(?:\.(?:""[^""]*""|[A-Za-z_][\w$]*))*$")]
    private static partial Regex IdentifierToken();
}
