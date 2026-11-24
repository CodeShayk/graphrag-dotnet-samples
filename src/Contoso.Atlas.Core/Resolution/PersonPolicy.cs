using System.Collections.Frozen;

namespace Contoso.Atlas.Core.Resolution;

/// <summary>
/// Listing 20.5: restricting what Atlas keeps about people. A PERSON entity keeps its name, type, aliases and the dated
/// role kinds Chapter 8 builds from claims (OWNS, LEADS, MEMBER_OF), with no free-text description; any other
/// relationship with a person endpoint is dropped at aggregation.
/// </summary>
public static class PersonPolicy
{
    private static readonly FrozenSet<string> RoleKinds =
        FrozenSet.ToFrozenSet(["OWNS", "LEADS", "MEMBER_OF"], StringComparer.Ordinal);

    // Relationships touching a person survive only as dated roles.
    public static bool Keep(GraphRelationship r, Func<string, string> typeOf)
        => (typeOf(r.SourceId) != "PERSON" && typeOf(r.TargetId) != "PERSON")
           || RoleKinds.Contains(r.Kind);

    // People get no summarized profile; name, type and aliases still embed for seeding.
    public static bool SummarizeDescription(string entityType) => entityType != "PERSON";
}
