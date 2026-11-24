using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Security;

public enum Exposure { Shared, Restricted, Mixed }

/// <summary>
/// Listing 20.2: dependency-based visibility of derived artifacts, with scoped variants for mixed ones. Every graph
/// search mode applies it: descriptions, relationships and reports an eng-all caller can't see are replaced by their
/// scoped variant or dropped.
/// </summary>
public static class DerivedVisibility
{
    public const string EngAll = "eng-all";

    // Visible only if the caller holds every group in the artifact's provenance.
    // An artifact with no recorded groups is treated as restricted (fail closed).
    public static bool IsVisible(IReadOnlyCollection<string> artifactGroups,
                                 IReadOnlySet<string> callerGroups)
        => artifactGroups.Count > 0 && artifactGroups.All(callerGroups.Contains);

    public static Exposure Classify(IReadOnlyCollection<string> provenanceGroups)
    {
        bool shared = provenanceGroups.Contains(EngAll);
        bool other  = provenanceGroups.Any(g => g != EngAll);
        return (shared, other) switch
        {
            (true, false) => Exposure.Shared,
            (true, true)  => Exposure.Mixed,
            _             => Exposure.Restricted,
        };
    }

    public static string? DescriptionFor(GraphEntity e, IReadOnlySet<string> callerGroups)
        => IsVisible(e.AclGroups, callerGroups) ? e.Description
         : callerGroups.Contains(EngAll) ? e.ScopedDescription   // null: no eng-all provenance
         : null;

    /// <summary>The same rule for a relationship: its description, its scoped variant, or null (drop the row).</summary>
    public static string? DescriptionFor(GraphRelationship r, IReadOnlySet<string> callerGroups)
        => IsVisible(r.AclGroups, callerGroups) ? r.Description
         : callerGroups.Contains(EngAll) ? r.ScopedDescription
         : null;

    /// <summary>The entity as the caller may see it, or null when it must disappear.</summary>
    public static GraphEntity? ForCaller(GraphEntity e, IReadOnlySet<string> callerGroups) =>
        DescriptionFor(e, callerGroups) is { } d ? e with { Description = d } : null;

    public static GraphRelationship? ForCaller(GraphRelationship r, IReadOnlySet<string> callerGroups) =>
        IsVisible(r.AclGroups, callerGroups) ? r
        : DescriptionFor(r, callerGroups) is { } d ? r with { Description = d, Weight = r.ScopedWeight ?? r.Weight }   // scoped weight
        : null;

    /// <summary>Chapter 20: the report the caller may read: the report, its scoped variant (eng-all), or none.</summary>
    public static Reports.CommunityReport? ForCaller(Reports.CommunityReport r, IReadOnlySet<string> callerGroups) =>
        IsVisible(r.AclGroups, callerGroups) ? r
        : callerGroups.Contains(EngAll) && r.ScopedVariant is { } variant && IsVisible(variant.AclGroups, callerGroups) ? variant
        : null;
}
