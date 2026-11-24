namespace Contoso.Atlas.Core.Communities;

public sealed record HubPolicy(
    IReadOnlyList<string> Excluded, IReadOnlyList<string> DownWeighted, double Factor);

public sealed record LeidenSettings(
    double Resolution, double Theta, int Seed, int MaxClusterSize, HubPolicy Hubs);

public sealed record CommunityAssignment(
    string EntityId, long CommunityId, IReadOnlyList<long> IntermediateIds);

public sealed record GraphCommunity(
    string Id, int Level, string? ParentId, IReadOnlyList<string> EntityIds);

public interface ICommunityDetector
{
    // scope == null: the whole entity graph; otherwise the subgraph induced by these ids.
    Task<IReadOnlyList<CommunityAssignment>> PartitionAsync(
        IReadOnlyList<string>? scope, LeidenSettings settings, CancellationToken ct);
}
