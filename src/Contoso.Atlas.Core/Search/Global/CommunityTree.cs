using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Search.Global;

/// <summary>A stored report with its place in the hierarchy.</summary>
public sealed record StoredReport(string CommunityId, int Level, string? ParentId, int Members, CommunityReport Report);

/// <summary>The community hierarchy as global search reads it, from <see cref="IGraphStore.GetCommunityReportsAsync"/>.</summary>
public sealed class CommunityTree
{
    private readonly IReadOnlyList<GraphCommunity> _communities;
    private readonly Dictionary<string, StoredReport> _reports;

    public CommunityTree(CommunityReportSet set)
    {
        _communities = set.Communities;
        var byId = set.Communities.ToDictionary(c => c.Id, StringComparer.Ordinal);
        _reports = set.Reports.Where(r => byId.ContainsKey(r.CommunityId)).ToDictionary(r => r.CommunityId,
            r => new StoredReport(r.CommunityId, byId[r.CommunityId].Level, byId[r.CommunityId].ParentId,
                byId[r.CommunityId].EntityIds.Count, r), StringComparer.Ordinal);
    }

    public IReadOnlyList<int> Levels => [.. _communities.Select(c => c.Level).Distinct().Order()];

    public int Communities => _communities.Count;

    /// <summary>The reports of every community at <paramref name="level"/>, in natural id order.</summary>
    public IReadOnlyList<StoredReport> AtLevel(int level) =>
        [.. _communities.Where(c => c.Level == level && _reports.ContainsKey(c.Id))
            .OrderBy(c => c.Id, CommunityIds.NaturalOrder).Select(c => _reports[c.Id])];

    /// <summary>The reports of a community's children (empty for a leaf).</summary>
    public IReadOnlyList<StoredReport> ChildrenOf(string communityId) =>
        [.. _communities.Where(c => c.ParentId == communityId && _reports.ContainsKey(c.Id))
            .OrderBy(c => c.Id, CommunityIds.NaturalOrder).Select(c => _reports[c.Id])];

    /// <summary>
    /// The level cover (Section 15.1): every community at <paramref name="level"/> plus every leaf at a coarser level,
    /// which has no descendants there, so each entity is covered once.
    /// </summary>
    public IReadOnlyList<StoredReport> Cover(int level)
    {
        var parents = _communities.Where(c => c.ParentId is not null).Select(c => c.ParentId!).ToHashSet(StringComparer.Ordinal);
        return [.. _communities.Where(c => c.Level == level || (c.Level < level && !parents.Contains(c.Id)))
            .Where(c => _reports.ContainsKey(c.Id))
            .OrderBy(c => c.Id, CommunityIds.NaturalOrder).Select(c => _reports[c.Id])];
    }

    /// <summary>Communities in the cover whose report is missing (quarantined at indexing time): never read.</summary>
    public IReadOnlyList<string> MissingReports(int level)
    {
        var parents = _communities.Where(c => c.ParentId is not null).Select(c => c.ParentId!).ToHashSet(StringComparer.Ordinal);
        return [.. _communities.Where(c => (c.Level == level || (c.Level < level && !parents.Contains(c.Id))) && !_reports.ContainsKey(c.Id))
            .Select(c => c.Id)];
    }
}
