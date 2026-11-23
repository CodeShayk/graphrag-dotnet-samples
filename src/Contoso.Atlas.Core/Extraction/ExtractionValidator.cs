using System.Globalization;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Extraction;

public sealed record ValidationOutcome(
    ExtractionResult Kept, IReadOnlyList<string> Errors, IReadOnlyList<string> Dropped);

public sealed record ClaimValidationOutcome(
    IReadOnlyList<ExtractedClaim> Kept, IReadOnlyList<string> Dropped, int DatesNulled);

public static class ExtractionValidator
{
    public static ValidationOutcome Validate(ExtractionResult result, string excerpt)
    {
        List<string> errors = [], dropped = [];
        string text = Collapse(excerpt);
        var entities = new List<ExtractedEntity>();
        foreach (var e in result.Entities ?? [])
        {
            if (e is null) { dropped.Add("null item"); continue; }
            string? problem =
                string.IsNullOrWhiteSpace(e.Name) ? "name is empty"
                : !EntityTypes.All.Contains(e.Type) ? $"type '{e.Type}' is not in the list"
                : !text.Contains(Collapse(e.Name), StringComparison.OrdinalIgnoreCase)
                    ? "name does not appear in the excerpt"
                : null;
            if (problem is null) { entities.Add(e); continue; }
            errors.Add($"Entity '{e.Name}': {problem}.");
            dropped.Add($"{e.Type}:{e.Name}: {problem}");
        }

        var declared = entities.Select(e => e.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var relationships = new List<ExtractedRelationship>();
        foreach (var r in result.Relationships ?? [])
        {
            if (r is null) { dropped.Add("null item"); continue; }
            // A null or blank endpoint is never declared, so it counts as a phantom.
            if (declared.Contains(r.Source?.Trim() ?? "") && declared.Contains(r.Target?.Trim() ?? ""))
            {
                relationships.Add(r with { Strength = Math.Clamp(r.Strength, 1, 10) });
                continue;
            }
            errors.Add($"Relationship '{r.Source}' -> '{r.Target}' names an entity missing from \"entities\".");
            dropped.Add($"phantom:{r.Source}->{r.Target}");
        }
        return new(new ExtractionResult(entities, relationships), errors, dropped);
    }

    // Shared with the claims check in Section 7.5: a name broken across a line still matches.
    public static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    /// <summary>
    /// Claims (Section 7.5): the source quote must occur in the excerpt body once whitespace is collapsed, and the type
    /// and status must come from the prompt's lists. A date that isn't yyyy-MM-dd is set to null and counted.
    /// </summary>
    public static ClaimValidationOutcome ValidateClaims(ClaimResult result, string excerpt)
    {
        string text = Collapse(excerpt);
        List<ExtractedClaim> kept = [];
        List<string> dropped = [];
        int nulled = 0;
        foreach (var c in result.Claims ?? [])
        {
            if (c is null) { dropped.Add("null item"); continue; }
            string? problem =
                !ClaimTypes.All.Contains(c.Type ?? "") ? $"type '{c.Type}' is not in the list"
                : !ClaimTypes.Statuses.Contains(c.Status ?? "") ? $"status '{c.Status}' is not in the list"
                : string.IsNullOrWhiteSpace(c.SourceQuote) ? "source quote is empty"
                : !text.Contains(Collapse(c.SourceQuote), StringComparison.OrdinalIgnoreCase) ? "quote does not appear in the excerpt"
                : null;
            if (problem is not null) { dropped.Add($"{c.Type}:{c.Subject}->{c.Object}: {problem}"); continue; }

            var (start, end) = (IsoDate(c.StartDate), IsoDate(c.EndDate));
            nulled += (c.StartDate is not null && start is null ? 1 : 0) + (c.EndDate is not null && end is null ? 1 : 0);
            kept.Add(c with { StartDate = start, EndDate = end });
        }
        return new(kept, dropped, nulled);
    }

    private static string? IsoDate(string? value) =>
        value is not null && DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
}
