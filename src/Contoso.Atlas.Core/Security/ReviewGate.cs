using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Security;

/// <summary>One of the review gate's four checks and what it found.</summary>
public sealed record GateCheck(string Name, bool Passed, IReadOnlyList<string> Details);

/// <summary>The gate's verdict on a run: every check, and whether the run may be published.</summary>
public sealed record ReviewGateResult(string RunId, string? PreviousRunId, IReadOnlyList<GateCheck> Checks, DateTimeOffset Checked)
{
    public bool Passed => Checks.All(c => c.Passed);
}

/// <summary>What the gate reads from a run record (Section 20.5's fourth check).</summary>
public sealed record GateRunFacts(IReadOnlyDictionary<string, string> Providers, IReadOnlyDictionary<string, string> Models,
    string ChatDigest, string EmbeddingDigest, string? PreviousChatDigest, string? PreviousEmbeddingDigest,
    int QuarantinedUnits, bool QuarantineReviewed, bool DigestChangeIntended,
    int ResidualCacheEntries = 0, IReadOnlyList<string>? ResidualStoreCopies = null);

/// <summary>A question row the gate asks (refusal and permission rows, Q5 under eng-all, Q6) and its outcome.</summary>
public sealed record GateQuestionRow(string QuestionId, string Scope, bool Passed, string Outcome);

/// <summary>
/// Section 20.5: a new index run serves questions only after four checks pass: a canary scan over every description,
/// relationship description and report (scoped variants included), a membership diff against the run it replaces,
/// the refusal and permission rows plus Q5 under eng-all and Q6, and the run record. If any fails, the previous run
/// keeps serving.
/// </summary>
public static class ReviewGate
{
    /// <summary>Every derived artifact the scan reads, with the groups each copy is visible to.</summary>
    public static IEnumerable<ScannedArtifact> Artifacts(IEnumerable<GraphEntity> entities, IEnumerable<GraphRelationship> relationships,
        IEnumerable<CommunityReport> reports, bool includeVariants)
    {
        foreach (var e in entities)
        {
            yield return new ScannedArtifact(e.Id, "entity description", e.Description, e.AclGroups);
            if (includeVariants && e.ScopedDescription is { } scoped)
                yield return new ScannedArtifact(e.Id, "entity description (scoped variant)", scoped, [DerivedVisibility.EngAll]);
        }
        foreach (var r in relationships)
        {
            var id = RelationshipKey.Of(r).ToString();
            yield return new ScannedArtifact(id, "relationship description", r.Description, r.AclGroups);
            if (includeVariants && r.ScopedDescription is { } scoped)
                yield return new ScannedArtifact(id, "relationship description (scoped variant)", scoped, [DerivedVisibility.EngAll]);
        }
        foreach (var r in reports)
        {
            yield return new ScannedArtifact(r.CommunityId, $"report (level {r.Level})", ReportText(r), r.AclGroups);
            if (includeVariants && r.ScopedVariant is { } variant)   // Chapter 20: the eng-all variant is scanned too
                yield return new ScannedArtifact(r.CommunityId, $"report (level {r.Level}, scoped variant)", ReportText(variant), variant.AclGroups);
        }
    }

    private static string ReportText(CommunityReport r) =>
        string.Join("\n", [r.Title, r.Summary, r.ImpactExplanation, .. r.Findings.Select(f => $"{f.Summary} {f.Explanation}")]);

    public static GateCheck Canary(IEnumerable<ScannedArtifact> artifacts)
    {
        var findings = CanaryScan.Scan(artifacts).ToList();
        return new GateCheck("canary scan", findings.Count == 0,
            [.. findings.Select(f => $"{f.Rule}: {f.Kind} {f.ArtifactId}")]);
    }

    /// <summary>
    /// The membership diff in both directions (Listing 11.6's best-match Jaccard): a community of the replaced run whose
    /// best match in the new run falls below <paramref name="collapse"/>, or the reverse, holds the run for review.
    /// </summary>
    public static GateCheck Membership(IReadOnlyList<GraphCommunity> previous, IReadOnlyList<GraphCommunity> current, double collapse = 0.5)
    {
        var details = new List<string>();
        foreach (var (from, to, label) in new[] { (previous, current, "previous→new"), (current, previous, "new→previous") })
            foreach (var level in from.Select(c => c.Level).Distinct().Order())
            {
                var targets = to.Where(c => c.Level == level).Select(c => c.EntityIds.ToHashSet(StringComparer.Ordinal)).ToList();
                foreach (var c in from.Where(c => c.Level == level && c.EntityIds.Count > 1))
                {
                    var set = c.EntityIds.ToHashSet(StringComparer.Ordinal);
                    double best = targets.Count == 0 ? 0 : targets.Max(t => Jaccard(set, t));
                    if (best < collapse) details.Add($"{label} level {level} {c.Id}: best-match Jaccard {best:F2}");
                }
            }
        return new GateCheck("membership diff", details.Count == 0, details);
    }

    public static double Jaccard(IReadOnlySet<string> a, IReadOnlySet<string> b) =>
        a.Count + b.Count == 0 ? 1 : a.Intersect(b).Count() / (double)a.Union(b).Count();

    public static GateCheck Questions(IReadOnlyList<GateQuestionRow> rows) =>
        new("question rows", rows.Count > 0 && rows.All(r => r.Passed),
            rows.Count == 0 ? ["no question rows were run"] : [.. rows.Select(r => $"{r.QuestionId} as {r.Scope}: {(r.Passed ? "pass" : "FAIL")} ({r.Outcome})")]);

    public static GateCheck RunRecord(GateRunFacts facts)
    {
        var problems = new List<string>();
        foreach (var (key, provider) in facts.Providers)
            if (!string.Equals(provider, "Ollama", StringComparison.Ordinal)) problems.Add($"{key} uses the provider {provider}");
        foreach (var (key, model) in facts.Models)
            if (model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase))
                problems.Add($"{key} uses the cloud tag {model}");
        if (!facts.DigestChangeIntended)
        {
            if (facts.PreviousChatDigest is { } c && c != facts.ChatDigest) problems.Add($"chat digest changed {c} → {facts.ChatDigest}");
            if (facts.PreviousEmbeddingDigest is { } e && e != facts.EmbeddingDigest) problems.Add($"embedding digest changed {e} → {facts.EmbeddingDigest}");
        }
        if (facts.ResidualCacheEntries > 0)
            problems.Add($"{facts.ResidualCacheEntries} cache scope entries survived an erasure");
        foreach (var copy in facts.ResidualStoreCopies ?? [])
            problems.Add($"erasure residue: {copy}");
        if (facts.QuarantinedUnits > 0 && !facts.QuarantineReviewed)
            problems.Add($"{facts.QuarantinedUnits} quarantined units await review");
        return new GateCheck("run record", problems.Count == 0, problems);
    }
}
