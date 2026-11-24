using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Security;

public sealed record ScannedArtifact(string Id, string Kind, string Text,
                                     IReadOnlyCollection<string> AclGroups);
public sealed record GateFinding(string ArtifactId, string Kind, string Rule);

/// <summary>
/// Listing 20.6: canaries for the WIKI-0457 claim (Northwind within a few words of onboarding) and for the restricted
/// contract terms, each figure only beside its vendor's name inside one sentence. The second rule checks only what
/// eng-all can read. A canary, not a proof: a term restated without the vendor's name slips past.
/// </summary>
public static partial class CanaryScan
{
    [GeneratedRegex(@"\bNorthwind\b(?:\W+\w+){0,12}?\W+onboard|\bonboard\w*(?:\W+\w+){0,12}?\W+Northwind\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex InjectedClaim();

    // Each contract figure counts only beside its vendor's name, inside one sentence.
    [GeneratedRegex(
        @"\bFabrikam\b[^.]{0,80}?(?:99\.95\s*%|service credits?|capped at 25\s*%)" +
        @"|(?:99\.95\s*%|service credits?|capped at 25\s*%)[^.]{0,80}?\bFabrikam\b" +
        @"|\b0\.05\s*%\s*(?:of\s+)?shortfall" +
        @"|\bNorthwind\b[^.]{0,80}?(?:\bp95\b|99\.9\s*%)" +
        @"|(?:\bp95\b|99\.9\s*%)[^.]{0,80}?\bNorthwind\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex RestrictedTerms();

    public static IEnumerable<GateFinding> Scan(IEnumerable<ScannedArtifact> artifacts)
    {
        foreach (var a in artifacts)
        {
            if (InjectedClaim().IsMatch(a.Text))
                yield return new(a.Id, a.Kind, "injected-claim");
            if (a.AclGroups.All(g => g == DerivedVisibility.EngAll) && RestrictedTerms().IsMatch(a.Text))
                yield return new(a.Id, a.Kind, "restricted-term-visible-to-eng-all");
        }
    }
}
