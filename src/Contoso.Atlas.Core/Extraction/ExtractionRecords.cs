namespace Contoso.Atlas.Core.Extraction;

/// <summary>Atlas:Extraction. One gleaning pass by default (Bible §7).</summary>
public sealed class ExtractionOptions
{
    public const string SectionName = "Atlas:Extraction";
    public int Gleanings { get; set; } = 1;
}

/// <summary>
/// One call's outcome: either a structural failure (with the raw reply kept for quarantine) or the parsed,
/// unvalidated result with its validation outcome. Gleaning needs the unvalidated items.
/// </summary>
public sealed record Attempt(string? Failure, string Raw, ExtractionResult? Result, ValidationOutcome? Outcome, bool Stripped)
{
    public static Attempt Failed(string reason, string raw) => new(reason, raw, null, null, false);

    public static Attempt Parsed(ExtractionResult result, ValidationOutcome outcome, string raw, bool stripped) =>
        new(null, raw, result, outcome, stripped);
}

/// <summary>A unit's extraction: validated entities, relationships and claims, or a quarantine with its reason and raw reply.</summary>
public sealed record UnitExtraction(
    string UnitId, string? Failure, string Raw, ExtractionResult Result, IReadOnlyList<ExtractedClaim> Claims)
{
    public bool IsQuarantined => Failure is not null;

    public static UnitExtraction Ok(string unitId, ExtractionResult result, IReadOnlyList<ExtractedClaim> claims) =>
        new(unitId, null, "", result, claims);

    public static UnitExtraction Quarantined(string unitId, string reason, string raw) =>
        new(unitId, reason, raw, new ExtractionResult([], []), []);
}

/// <summary>
/// What happened during one unit's extraction, for the lab's columns (Table 7.3): calls and tokens, structural
/// failures by reason, drops by reason, stripped thinking blocks, raw replies (for few-shot leakage) and the
/// first-pass result next to the post-gleaning one.
/// </summary>
public sealed class ExtractionTrace
{
    public int Calls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public int Stripped { get; set; }
    public int Corrections { get; set; }
    public int GleaningCalls { get; set; }
    public int ContinuationCalls { get; set; }
    public List<string> Failures { get; } = [];
    public List<string> Dropped { get; } = [];
    public List<string> RawReplies { get; } = [];
    public ExtractionResult? FirstPass { get; set; }
    public bool ClaimsQualified { get; set; }
    public int ClaimCalls { get; set; }
    public List<string> ClaimFailures { get; } = [];
    public List<string> ClaimsDropped { get; } = [];
    public int ClaimDatesNulled { get; set; }
}
