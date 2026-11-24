using System.Collections.Concurrent;
using System.Text.Json;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Reports;

/// <summary>One report call: what it cost, what the probe said, how the context was built and how it ended.</summary>
public sealed record ReportCall(
    string CommunityId, int Level, int Budget, double Seconds, int EstimatedTokens, long? InputTokens, long? OutputTokens,
    string Verdict, string? FinishReason, bool Trimmed, int Substituted, string Outcome);

/// <summary>Listing 12.5's counts for one report.</summary>
public sealed record CitationStats(string CommunityId, int Kept, int Unsupplied, int EntityCited, int Dropped);

/// <summary>What a report run did, collected across the generator's parallel calls for the lab to write out.</summary>
public sealed class ReportRunLog
{
    private readonly ConcurrentQueue<ReportCall> _calls = new();
    private readonly ConcurrentQueue<CitationStats> _citations = new();
    private readonly ConcurrentQueue<string> _quarantined = new();

    public IReadOnlyList<ReportCall> Calls => [.. _calls];
    public IReadOnlyList<CitationStats> Citations => [.. _citations];
    public IReadOnlyList<string> Quarantined => [.. _quarantined];

    public void Call(ReportCall call) => _calls.Enqueue(call);
    public void Cited(CitationStats stats) => _citations.Enqueue(stats);
    public void Quarantine(string communityId) => _quarantined.Enqueue(communityId);
}

/// <summary>Where a community whose report failed twice goes.</summary>
public interface IReportQuarantine
{
    Task WriteAsync(string communityId, CancellationToken ct);
}

/// <summary>Records quarantined communities in the run log only.</summary>
public sealed class LoggedReportQuarantine(ReportRunLog runLog) : IReportQuarantine
{
    public Task WriteAsync(string communityId, CancellationToken ct)
    {
        runLog.Quarantine(communityId);
        return Task.CompletedTask;
    }
}

/// <summary>Appends one JSON line per quarantined community, with the outcome of every call it got, to a file.</summary>
public sealed class FileReportQuarantine(string path, ReportRunLog runLog) : IReportQuarantine
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task WriteAsync(string communityId, CancellationToken ct)
    {
        runLog.Quarantine(communityId);
        var calls = runLog.Calls.Where(c => c.CommunityId == communityId)
            .Select(c => new { c.Budget, c.Outcome, c.Verdict, c.FinishReason, c.InputTokens, c.OutputTokens }).ToList();
        var line = JsonSerializer.Serialize(new { communityId, calls }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await _gate.WaitAsync(ct);
        try
        {
            await File.AppendAllLinesAsync(path, [line], ct);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>A community's members and the relationships between them, as the report context reads them.</summary>
public sealed record MemberGraph(IReadOnlyList<GraphEntity> Entities, IReadOnlyList<GraphRelationship> Relationships)
{
    /// <summary>
    /// Removes what the substituted children's reports already cover: relationships with both ends inside the same
    /// substituted child, and that child's entities unless a kept (cross-child) relationship still needs them.
    /// </summary>
    public MemberGraph WithoutInternalTo(IReadOnlyList<GraphCommunity> substituted)
    {
        var childOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in substituted)
            foreach (var id in child.EntityIds) childOf.TryAdd(id, child.Id);

        var kept = Relationships.Where(r => !(childOf.TryGetValue(r.SourceId, out var a)
                                              && childOf.TryGetValue(r.TargetId, out var b) && a == b)).ToList();
        var needed = kept.SelectMany(r => new[] { r.SourceId, r.TargetId }).ToHashSet(StringComparer.Ordinal);
        return new MemberGraph([.. Entities.Where(e => !childOf.ContainsKey(e.Id) || needed.Contains(e.Id))], kept);
    }
}
