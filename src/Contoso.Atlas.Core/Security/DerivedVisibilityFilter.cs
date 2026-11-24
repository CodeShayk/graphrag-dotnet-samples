using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Security;

/// <summary>
/// Chapter 20: Listing 20.2's rule applied to what a search mode read. Entities and relationships an eng-all caller
/// can't see are replaced by their scoped variant or dropped; reports are kept only when the caller holds every group
/// in their provenance. Registered by AddAtlasAsk (from Chapter 20), so local search, global search and DRIFT apply
/// it; Chapter 14's lab, which doesn't register it, keeps that chapter's interim rule.
/// </summary>
public sealed class DerivedVisibilityFilter
{
    public LocalCandidates Apply(LocalCandidates c, IReadOnlySet<string> scope)
    {
        int hidden = 0;
        var entities = new Dictionary<string, GraphEntity>(StringComparer.Ordinal);
        var hiddenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, e) in c.Entities)
            if (DerivedVisibility.ForCaller(e, scope) is { } visible) entities[id] = visible;
            else { hidden++; hiddenIds.Add(id); }
        var edges = new List<RankedEdge>();
        foreach (var edge in c.Edges)
            if (DerivedVisibility.ForCaller(edge.Relationship, scope) is { } r
                && !hiddenIds.Contains(r.SourceId) && !hiddenIds.Contains(r.TargetId))
                edges.Add(edge with { Relationship = r });
            else hidden++;
        var reports = c.Reports.Select(r => DerivedVisibility.ForCaller(r, scope)).OfType<CommunityReport>().ToList();
        hidden += c.Reports.Count - reports.Count;
        var seeds = c.Seeds with { Seeds = [.. c.Seeds.Seeds.Where(s => !hiddenIds.Contains(s.EntityId))] };
        return c with { Seeds = seeds, Entities = entities, Edges = edges, Reports = reports, HiddenByScope = hidden };
    }

    /// <summary>Reports the caller may read; a mixed report is replaced by its scoped variant for an eng-all caller.</summary>
    public CommunityReportSet Apply(CommunityReportSet set, IReadOnlySet<string> scope) =>
        set with { Reports = [.. set.Reports.Select(r => DerivedVisibility.ForCaller(r, scope)).OfType<CommunityReport>()] };
}
