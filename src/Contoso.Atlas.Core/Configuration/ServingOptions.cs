using System.Globalization;

namespace Contoso.Atlas.Core.Configuration;

/// <summary>
/// Atlas:Serving (Chapter 19): the batch window index and evaluation runs start in, the quiet period after the last
/// query-lease renewal before batch work resumes, how often batch work polls the run store, and the slots each model's
/// gate admits (equal to the server's OLLAMA_NUM_PARALLEL, which Atlas can't read).
/// </summary>
public sealed class ServingOptions
{
    public const string SectionName = "Atlas:Serving";

    /// <summary>"19:00-07:00" (local time; a window may cross midnight), or "always" for no window.</summary>
    public string BatchWindow { get; set; } = "19:00-07:00";
    public TimeSpan QuietPeriod { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public int SlotsPerModel { get; set; } = 2;

    /// <summary>A query lease's expiry and how often the API renews it (30 s and 10 s).</summary>
    public TimeSpan LeaseExpiry { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan LeaseRenewal { get; set; } = TimeSpan.FromSeconds(10);

    public static bool InWindow(string window, TimeOnly time)
    {
        if (string.Equals(window.Trim(), "always", StringComparison.OrdinalIgnoreCase)) return true;
        var parts = window.Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !TimeOnly.TryParseExact(parts[0], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !TimeOnly.TryParseExact(parts[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            throw new FormatException($"Atlas:Serving:BatchWindow must look like 19:00-07:00 or be 'always', not '{window}'.");
        return start <= end ? time >= start && time < end : time >= start || time < end;   // crossing midnight
    }
}
