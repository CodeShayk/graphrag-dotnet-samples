using System.Globalization;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// Source dates from the places Table 5.1 lists: a labelled date in the text (incident date, last reviewed,
/// effective date), any ISO date in a handoff note, and the ISO week in a handoff id. Never a file timestamp.
/// </summary>
public static partial class SourceDates
{
    public static DateOnly? Parse(string value) =>
        DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>The first labelled date in the text: "Incident date: 2025-03-11", "Last reviewed: 2025-07-08", "takes effect on 2024-01-15".</summary>
    public static DateOnly? Labelled(string text) =>
        LabelledDate().Match(text) is { Success: true } m ? Parse(m.Groups["date"].Value) : null;

    /// <summary>The first ISO date anywhere in the text (used for handoff notes, whose dates are unlabelled).</summary>
    public static DateOnly? FirstIsoDate(string text) =>
        IsoDate().Match(text) is { Success: true } m ? Parse(m.Value) : null;

    /// <summary>The Monday of the ISO 8601 week named in a handoff id: HO-2025-W37 -> 2025-09-08.</summary>
    public static DateOnly? FromIsoWeekId(string corpusId)
    {
        var m = HandoffId().Match(corpusId);
        if (!m.Success) return null;
        var (year, week) = (int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture),
                            int.Parse(m.Groups["week"].Value, CultureInfo.InvariantCulture));
        return week is < 1 or > 53 ? null : DateOnly.FromDateTime(ISOWeek.ToDateTime(year, week, DayOfWeek.Monday));
    }

    /// <summary>A date written in a note's text takes precedence over the week in its id.</summary>
    public static DateOnly? ForHandoff(string corpusId, string text) => FirstIsoDate(text) ?? FromIsoWeekId(corpusId);

    [GeneratedRegex(@"(?:incident date|last reviewed|effective date|effective|takes effect on|date)\s*:?\s*(?<date>\d{4}-\d{2}-\d{2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex LabelledDate();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b")]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"^HO-(?<year>\d{4})-W(?<week>\d{2})$")]
    private static partial Regex HandoffId();
}
