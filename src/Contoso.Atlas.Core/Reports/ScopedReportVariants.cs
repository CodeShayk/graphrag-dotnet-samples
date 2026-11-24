using Contoso.Atlas.Core.Security;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Reports;

/// <summary>
/// Chapter 20: scoped report variants. Each mixed community gets a second report built from what an eng-all caller
/// may see: entities with their scoped descriptions, relationships visible to eng-all (with their scoped description
/// and weight), and, when the parent overflows its budget, its children's scoped variants or shared reports, never
/// their full reports. The variant's AclGroups are eng-all, and its findings keep only eng-all text units.
/// Registered by AddAtlasReports, so ReportGenerator builds variants from Chapter 20 on.
/// </summary>
public sealed class ScopedReportVariants(IGraphStore store)
{
    private static readonly IReadOnlySet<string> EngAll = new HashSet<string>(StringComparer.Ordinal) { DerivedVisibility.EngAll };

    /// <summary>The members and edges as an eng-all caller sees them.</summary>
    public static MemberGraph Visible(MemberGraph graph)
    {
        var entities = graph.Entities.Select(e => DerivedVisibility.ForCaller(e, EngAll)).OfType<GraphEntity>().ToList();
        var ids = entities.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var relationships = graph.Relationships.Select(r => DerivedVisibility.ForCaller(r, EngAll)).OfType<GraphRelationship>()
            .Where(r => ids.Contains(r.SourceId) && ids.Contains(r.TargetId)).ToList();
        return new MemberGraph(entities, relationships);
    }

    /// <summary>The report an eng-all caller may read for a community: the shared report, the variant, or none.</summary>
    public static CommunityReport? ForEngAll(CommunityReport report) =>
        DerivedVisibility.IsVisible(report.AclGroups, EngAll) ? report : report.ScopedVariant;

    /// <summary>Marks a resolved report as the eng-all variant: eng-all groups, eng-all units and documents only.</summary>
    public async Task<CommunityReport?> ScopeAsync(CommunityReport report, CancellationToken ct)
    {
        var unitIds = report.Findings.SelectMany(f => f.TextUnitIds).Distinct().ToList();
        var units = await store.GetTextUnitsAsync(unitIds, ct);
        var shared = units.Where(u => u.AclGroup == DerivedVisibility.EngAll).ToDictionary(u => u.Id, StringComparer.Ordinal);
        var findings = report.Findings
            .Select(f => f with { TextUnitIds = [.. f.TextUnitIds.Where(shared.ContainsKey)] })
            .Where(f => f.TextUnitIds.Count > 0).ToList();
        if (findings.Count == 0) return null;
        return report with
        {
            Findings = findings,
            SourceDocumentIds = [.. findings.SelectMany(f => f.TextUnitIds).Select(id => shared[id].DocumentId).Distinct().Order(StringComparer.Ordinal)],
            AclGroups = [DerivedVisibility.EngAll],
        };
    }
}
