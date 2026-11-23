namespace Contoso.Atlas.Core.Parsing;

public static class AdrStatus
{
    private static readonly Dictionary<string, string> Canonical = new(StringComparer.OrdinalIgnoreCase)
    {
        ["accepted"] = "Accepted",
        ["approved"] = "Accepted",
        ["proposed"] = "Proposed",
        ["superseded"] = "Superseded",
        ["deprecated"] = "Deprecated",
        ["rejected"] = "Rejected",
    };

    public static (string Status, ParseWarning? Warning) Map(string? raw)
    {
        var value = raw?.Trim() ?? "";
        return Canonical.TryGetValue(value, out var status)
            ? (status, null)
            : (value, new ParseWarning("adr.status.unmapped", $"Status '{value}' kept as written"));
    }
}
