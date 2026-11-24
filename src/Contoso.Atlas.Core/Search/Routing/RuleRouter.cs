using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Hybrid;

namespace Contoso.Atlas.Core.Search.Routing;

public enum QuestionType { Lookup, Entity, MultiHop, Global, Temporal }
public sealed record Route(string Mode, QuestionType? Type, string Reason, bool PinIdentifiers);

/// <summary>Listing 17.5: narrow regular-expression rules, checked in a fixed order; null means ask the classifier.</summary>
public sealed partial class RuleRouter(AliasTable aliases)
{
    private const RegexOptions I = RegexOptions.IgnoreCase;
    [GeneratedRegex(@"\b(what changed|has it worked|since (?:the|ADR|PM|\d{4}))", I)] private static partial Regex Change();
    [GeneratedRegex(@"\b(across|recurring|trends?|themes?|all (?:of )?our)\b", I)]  private static partial Regex Global();
    [GeneratedRegex(@"\b(goes down|what breaks|depends? on|who do i page|downstream)\b", I)] private static partial Regex Dependency();
    [GeneratedRegex(@"\b(who owned|as of|at the time|when .+ happened)\b", I)]      private static partial Regex Temporal();

    public Route? TryRoute(string question)
    {
        var pin = KeywordQuery.Identifiers(question).Count > 0;
        if (Change().IsMatch(question))     return new("drift", QuestionType.Global, "change cue", pin);
        if (Global().IsMatch(question))
            return pin ? new("drift", QuestionType.Global, "global cue + identifier", pin)
                       : new("global", QuestionType.Global, "global cue", pin);
        if (Dependency().IsMatch(question)) return new("local", QuestionType.MultiHop, "dependency cue", pin);
        if (Temporal().IsMatch(question))   return new("local", QuestionType.Temporal, "temporal cue", pin);
        if (aliases.CandidatesIn(question).Count > 0)
                                            return new("local", QuestionType.Entity, "alias match", pin);
        if (pin)                            return new("local", QuestionType.Lookup, "identifier", pin);
        return null;                        // no rule fired: ask the classifier
    }
}
