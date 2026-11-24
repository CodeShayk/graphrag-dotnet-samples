using System.ComponentModel;

namespace Contoso.Atlas.Core.Reports;

// Filled by the model. Handles such as "R12" or "S3" name rows in the prompt.
public sealed record FindingDraft(
    [property: Description("One sentence stating the finding.")] string Summary,
    [property: Description("At most 80 words, using only the supplied rows.")] string Explanation,
    [property: Description("Handles of the R or S rows that support it, e.g. R12.")] List<string> Sources);

public sealed record ReportDraft(
    [property: Description("A short title naming the main entities.")] string Title,
    [property: Description("At most 120 words on what the members have in common.")] string Summary,
    [property: Description("0 (negligible) to 10 (critical) for running Contoso's services.")] double Impact,
    [property: Description("One or two sentences justifying the impact.")] string ImpactExplanation,
    [property: Description("Three to eight findings.")] List<FindingDraft> Findings);

// Stored by Atlas. Every id below was attached by code.
public sealed record Finding(string Summary, string Explanation,
    IReadOnlyList<string> RelationshipIds, IReadOnlyList<string> TextUnitIds);

public sealed record CommunityReport(
    string CommunityId, int Level, string Title, string Summary,
    double Impact, string ImpactExplanation, IReadOnlyList<Finding> Findings,
    IReadOnlyList<string> SourceDocumentIds, IReadOnlyList<string> AclGroups,
    IReadOnlyList<string> Flags, string MembershipHash, string PromptVersion)
{
    /// <summary>
    /// Chapter 20: a mixed community's second report, built from what an eng-all caller may see (scoped descriptions,
    /// eng-all relationships, children's scoped variants), with AclGroups set to eng-all; null for other reports.
    /// </summary>
    public CommunityReport? ScopedVariant { get; init; }
}
