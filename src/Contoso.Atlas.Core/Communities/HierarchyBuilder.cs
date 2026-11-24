using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Core.Communities;

/// <summary>
/// GraphRAG's hierarchy on either backend: partition the whole graph, re-partition every community over
/// MaxClusterSize, and repeat. The recursion depth is the level (0 = root = coarsest); ids such as c3, c3.1 and
/// c3.1.0 carry the level as the number of dots. A community that won't split, or reaches the depth limit, stays as
/// an oversized leaf and is logged.
/// </summary>
public sealed class HierarchyBuilder(ICommunityDetector detector, ILogger<HierarchyBuilder> logger)
{
    public async Task<IReadOnlyList<GraphCommunity>> BuildAsync(LeidenSettings s, CancellationToken ct)
    {
        const int MaxDepth = 8;                                  // second guard
        var result = new List<GraphCommunity>();
        var pending = new Queue<(IReadOnlyList<string>? Scope, int Level, string? ParentId)>();
        pending.Enqueue((null, 0, null));

        while (pending.TryDequeue(out var job))
        {
            ct.ThrowIfCancellationRequested();
            var groups = (await detector.PartitionAsync(job.Scope, s, ct))
                .GroupBy(a => a.CommunityId)
                .Select(g => g.Select(a => a.EntityId).Order(StringComparer.Ordinal).ToList())
                .OrderBy(m => m[0], StringComparer.Ordinal)
                .ToList();

            if (job.Scope is not null && groups.Count < 2)
            {
                logger.LogWarning("Community {Id} did not split; kept as an oversized leaf.", job.ParentId);
                continue;
            }
            for (int i = 0; i < groups.Count; i++)
            {
                string id = job.ParentId is null ? $"c{i}" : $"{job.ParentId}.{i}";
                result.Add(new GraphCommunity(id, job.Level, job.ParentId, groups[i]));
                if (groups[i].Count > s.MaxClusterSize)
                {
                    if (job.Level + 1 < MaxDepth) pending.Enqueue((groups[i], job.Level + 1, id));
                    else logger.LogWarning("Community {Id} hit the depth limit; kept as an oversized leaf.", id);
                }
            }
        }
        return result;
    }
}
