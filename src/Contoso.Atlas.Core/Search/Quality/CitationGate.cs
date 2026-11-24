using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Search.Quality;

/// <summary>A claim anchor (a corpus identifier or a resolved entity) and every surface form that supports it.</summary>
public sealed record Anchor(string Text, IReadOnlyList<string> Surfaces);

/// <summary>
/// The sentences that survived, and why the others didn't: Unsupplied counts cited handles the context never supplied,
/// Unsupported sentences whose passages lack an anchor, Unanchored kept sentences the check couldn't test, and Uncited
/// sentences that cite nothing.
/// </summary>
public sealed record GateResult(
    IReadOnlyList<string> Kept, int Unsupplied, int Unsupported, int Unanchored, int Uncited);

public static class Anchors
{
    public static bool ContainsWord(string passage, string surface) => Regex.IsMatch(passage,
        $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(surface)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);
}

/// <summary>Finds the anchors in a sentence, each with every alias the graph stores for it.</summary>
public interface IAnchorExtractor
{
    IReadOnlyList<Anchor> In(string text);
}

/// <summary>
/// Listing 17.10: the citation gate every mode ends at. A sentence survives when at least one of its cited handles was
/// supplied and every anchor in it appears, in some surface form, as a whole word in a passage it validly cites.
/// </summary>
public sealed partial class CitationGate(IAnchorExtractor anchors)
{
    [GeneratedRegex(@"\[(?<h>[A-Z]\d+(?:\s*,\s*[A-Z]\d+)*)\]")] private static partial Regex Handle();

    public GateResult Check(IEnumerable<string> sentences, IReadOnlyDictionary<string, string> supplied)
    {
        var kept = new List<string>();
        int unsupplied = 0, unsupported = 0, unanchored = 0, uncited = 0;
        foreach (var sentence in sentences)
        {
            var passages = new List<string>();
            foreach (Match m in Handle().Matches(sentence))
                foreach (var h in m.Groups["h"].Value.Split(',', StringSplitOptions.TrimEntries))
                    if (supplied.TryGetValue(h, out var text)) passages.Add(text);
                    else unsupplied++;
            if (passages.Count == 0)                       // nothing supplied backs this sentence
            {
                if (!Handle().IsMatch(sentence)) uncited++;
                continue;
            }

            var claimAnchors = anchors.In(Handle().Replace(sentence, ""));
            if (claimAnchors.Count == 0) { unanchored++; kept.Add(sentence); }
            else if (claimAnchors.All(a => passages.Any(p => a.Surfaces.Any(s => Anchors.ContainsWord(p, s)))))
                kept.Add(sentence);
            else unsupported++;
        }
        return new(kept, unsupplied, unsupported, unanchored, uncited);
    }

    /// <summary>The handles a sentence cites, alone ([R4]) or grouped ([P1, P4]).</summary>
    public static IReadOnlyList<string> HandlesIn(string sentence) =>
        [.. Handle().Matches(sentence).SelectMany(m => m.Groups["h"].Value.Split(',', StringSplitOptions.TrimEntries)).Distinct()];
}
