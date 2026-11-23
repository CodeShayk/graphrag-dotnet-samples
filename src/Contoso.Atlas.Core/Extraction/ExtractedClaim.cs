using System.ComponentModel;

namespace Contoso.Atlas.Core.Extraction;

public static class ClaimTypes
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { "OWNS", "LEADS", "MEMBER_OF" };
    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal) { "TRUE", "FALSE", "SUSPECTED" };
}

/// <summary>
/// A dated assertion with its evidence (Section 7.5). Dates are strings on purpose: "July 2025" in a date-typed
/// field would break deserialization of the whole result, so code parses them and nulls the ones that don't parse.
/// </summary>
public sealed record ExtractedClaim(
    [property: Description("The team or person the claim is about")] string Subject,
    [property: Description("The service or team the subject owns, leads or belongs to")] string Object,
    [property: Description("OWNS, LEADS or MEMBER_OF")] string Type,
    [property: Description("TRUE, FALSE or SUSPECTED")] string Status,
    [property: Description("ISO date the claim starts, only when the excerpt states it")] string? StartDate,
    [property: Description("ISO date the claim ends, only when the excerpt states it")] string? EndDate,
    [property: Description("The claim in one sentence")] string Description,
    [property: Description("The shortest sentence from the excerpt that supports the claim, copied without changes")] string SourceQuote);

public sealed record ClaimResult(List<ExtractedClaim> Claims);

/// <summary>A kept claim with the provenance code attaches: its text unit, its document and the document's source date.</summary>
public sealed record ClaimRecord(string TextUnitId, string DocumentId, DateOnly? DocumentDate, ExtractedClaim Claim);
