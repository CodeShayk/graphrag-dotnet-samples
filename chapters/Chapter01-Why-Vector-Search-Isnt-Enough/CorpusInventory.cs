using System.Text.Json;
using System.Text.RegularExpressions;

namespace Contoso.Atlas.Labs.Chapter01;

/// <summary>One corpus file as the inventory sees it: its corpus id, type, format and ACL group.</summary>
public sealed record InventoryItem(string CorpusId, string Type, string Format, string AclGroup, int? Year, string RelativePath);

/// <summary>The counts Chapter 1's lab prints and compares with Table 1.1.</summary>
public sealed record InventoryReport(
    IReadOnlyList<InventoryItem> Items,
    IReadOnlyDictionary<string, int> ByType,
    IReadOnlyDictionary<string, int> ByFormat,
    IReadOnlyDictionary<string, int> ByAclGroup,
    IReadOnlyDictionary<string, int> PostmortemsByFormat,
    IReadOnlyDictionary<string, int> HandoffNotesByFormat,
    int Postmortems2025,
    IReadOnlyList<string> MissingFromAcl,
    IReadOnlyList<string> UnknownFiles)
{
    public int Total => Items.Count;
}

/// <summary>
/// Counts the documents in a corpus folder by type (from the corpus id prefix), by format (from the file
/// extension) and by ACL group (from the corpus's acl.json manifest). Nothing is parsed: this is an inventory.
/// </summary>
public static partial class CorpusInventory
{
    public const string AclManifest = "acl.json";
    public const string AliasFile = "aliases.json";       // Chapter 8's curated alias table
    public const string MissingAcl = "(missing from acl.json)";

    private static readonly (string Prefix, string Type)[] Types =
    [
        ("PM-", "Postmortem"), ("ADR-", "ADR"), ("RB-", "Runbook"),
        ("WIKI-", "Wiki page"), ("HO-", "Handoff note"), ("CTR-", "Contract"),
    ];

    private static readonly Dictionary<string, string> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".md"] = "Markdown", [".docx"] = "Word", [".html"] = "HTML", [".htm"] = "HTML",
        [".pdf"] = "PDF", [".txt"] = "Plain text",
    };

    public static InventoryReport Take(string corpusDirectory)
    {
        var aclPath = Path.Combine(corpusDirectory, AclManifest);
        var acl = File.Exists(aclPath)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(aclPath)) ?? []
            : [];

        var items = new List<InventoryItem>();
        var unknown = new List<string>();
        foreach (var file in Directory.EnumerateFiles(corpusDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(corpusDirectory, file).Replace('\\', '/');
            if (relative is AclManifest or AliasFile) continue;            // manifests, not documents

            var id = Path.GetFileNameWithoutExtension(file);
            var type = Types.FirstOrDefault(t => id.StartsWith(t.Prefix, StringComparison.Ordinal)).Type;
            if (type is null || !Formats.TryGetValue(Path.GetExtension(file), out var format))
            {
                unknown.Add(relative);
                continue;
            }
            items.Add(new InventoryItem(id, type, format, acl.GetValueOrDefault(id, MissingAcl), Year(id), relative));
        }

        return new InventoryReport(
            items,
            Count(items, i => i.Type),
            Count(items, i => i.Format),
            Count(items, i => i.AclGroup),
            Count(items.Where(i => i.Type == "Postmortem"), i => i.Format),
            Count(items.Where(i => i.Type == "Handoff note"), i => i.Format),
            items.Count(i => i.Type == "Postmortem" && i.Year == 2025),
            [.. items.Where(i => i.AclGroup == MissingAcl).Select(i => i.CorpusId)],
            unknown);
    }

    private static int? Year(string id) =>
        YearInId().Match(id) is { Success: true } m ? int.Parse(m.Groups["year"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static Dictionary<string, int> Count(IEnumerable<InventoryItem> items, Func<InventoryItem, string> key) =>
        items.GroupBy(key).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count());

    [GeneratedRegex(@"^(PM|HO|CTR-[A-Z]+)-(?<year>\d{4})")]
    private static partial Regex YearInId();
}
