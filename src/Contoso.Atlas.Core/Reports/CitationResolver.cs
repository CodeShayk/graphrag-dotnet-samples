using System.Security.Cryptography;
using System.Text;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Core.Reports;

/// <summary>
/// Turns a draft's handles into stored relationship keys and text-unit ids, drops handles that weren't supplied and
/// findings left without a citable source, and attaches what no model should write: source documents, access groups,
/// flags, the membership hash and the prompt version.
/// </summary>
public sealed class CitationResolver(IGraphStore store, ReportPrompt prompt, ReportRunLog runLog, ILogger<CitationResolver> log)
{
    public async Task<CommunityReport?> ResolveAsync(GraphCommunity community,
        IReadOnlyList<GraphEntity> members, ReportDraft draft, ReportContext context, CancellationToken ct)
    {
        var findings = new List<Finding>();
        int unsupplied = 0, entityCited = 0, unsupported = 0;
        foreach (var f in draft.Findings)
        {
            var rels = new SortedSet<string>(StringComparer.Ordinal);
            var units = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var handle in f.Sources.Select(s => s.Trim()))
            {
                if (context.Relationships.TryGetValue(handle, out var rel))
                {   // stored key from Chapters 8 and 9: source, target and kind
                    rels.Add($"{rel.SourceId}|{rel.TargetId}|{rel.Kind}");
                    units.UnionWith(rel.TextUnitIds);
                }
                else if (context.SubReports.TryGetValue(handle, out var sub))
                    foreach (var sf in sub.Findings) { rels.UnionWith(sf.RelationshipIds); units.UnionWith(sf.TextUnitIds); }
                else if (context.EntityHandles.Contains(handle)) entityCited++;   // supplied, but not citable
                else unsupplied++;                         // cited, but never in this prompt
            }
            if (units.Count == 0) { unsupported++; continue; }
            findings.Add(new Finding(f.Summary, f.Explanation, [.. rels], [.. units]));
        }
        log.LogInformation("report.citations {Community}: kept {Kept}, unsupplied {Unsupplied}, entityCited {EntityCited}, dropped {Dropped}",
            community.Id, findings.Count, unsupplied, entityCited, unsupported);
        runLog.Cited(new CitationStats(community.Id, findings.Count, unsupplied, entityCited, unsupported));
        if (findings.Count == 0) return null;

        // Chapter 9's provenance walk (Listing 9.14), once per member entity
        var provenance = new List<ProvenanceRecord>();
        foreach (var entityId in community.EntityIds)
            provenance.AddRange(await store.GetProvenanceAsync(entityId, ct));
        return new CommunityReport(community.Id, community.Level, draft.Title, draft.Summary,
            Math.Clamp(draft.Impact, 0, 10), draft.ImpactExplanation, findings,
            [.. provenance.Select(p => p.DocumentId).Distinct().Order(StringComparer.Ordinal)],
            [.. provenance.Select(p => p.AclGroup).Distinct().Order(StringComparer.Ordinal)],
            [.. members.SelectMany(m => m.Flags).Distinct().Order(StringComparer.Ordinal)],
            MembershipHash(community.EntityIds), prompt.Version);
    }

    /// <summary>SHA-256 over the ordinally sorted member ids, one per line, lowercase hex.</summary>
    public static string MembershipHash(IEnumerable<string> entityIds) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', entityIds.Distinct().Order(StringComparer.Ordinal)))));
}
