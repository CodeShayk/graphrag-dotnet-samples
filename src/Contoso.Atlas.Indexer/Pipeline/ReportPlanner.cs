using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Reports;

namespace Contoso.Atlas.Indexer.Pipeline;

public sealed record ReportPlan(
    IReadOnlyList<CommunityReport> Reuse, IReadOnlyList<GraphCommunity> Regenerate,
    IReadOnlyList<string> RetireIds);

public static class ReportPlanner
{
    public static ReportPlan Plan(IReadOnlyList<GraphCommunity> communities,
        IReadOnlyList<CommunityReport> stored, IReadOnlySet<string> dirtyEntityIds,
        string promptVersion)                                  // community-report@v1
    {
        var byKey = stored.ToDictionary(r => (r.MembershipHash, r.Level, r.PromptVersion));
        List<CommunityReport> reuse = [];
        List<GraphCommunity> regenerate = [];
        var regenerated = new HashSet<string>(StringComparer.Ordinal);

        foreach (GraphCommunity c in communities.OrderByDescending(c => c.Level))   // children first
        {
            bool childChanged = communities.Any(k => k.ParentId == c.Id && regenerated.Contains(k.Id));
            if (!childChanged && !c.EntityIds.Any(dirtyEntityIds.Contains)
                && byKey.TryGetValue((CitationResolver.MembershipHash(c.EntityIds), c.Level, promptVersion),
                                     out var old))
                reuse.Add(old with { CommunityId = c.Id });
            else
            {
                regenerate.Add(c);
                regenerated.Add(c.Id);
            }
        }
        var current = communities.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return new ReportPlan(reuse, regenerate,
            [.. stored.Select(r => r.CommunityId).Where(id => !current.Contains(id))]);
    }
}
