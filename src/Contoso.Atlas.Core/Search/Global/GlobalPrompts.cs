using System.Text;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Reports;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Search.Global;

/// <summary>A finding a map point cites: its community and its index in the report's findings.</summary>
public sealed record FindingRef(string CommunityId, int FindingIndex)
{
    public override string ToString() => $"{CommunityId}#F{FindingIndex + 1}";
}

/// <summary>
/// global-map@v1 (Listing 15.2), global-reduce@v1 (15.4) and global-rate@v1 (15.6). A map batch renders each report as
/// its title, summary and findings, every finding under a batch-local handle (F1, F2, ...) that maps back to its
/// community and finding index; the impact rating is left out. Copies of the data tags inside text are neutralized.
/// </summary>
public sealed partial class GlobalPrompts(string map, string reduce, string rate, TokenCounter tokens)
{
    public static GlobalPrompts Load(string promptsDirectory, TokenCounter tokens)
    {
        string Read(string name) => File.ReadAllText(Path.Combine(promptsDirectory, name)).ReplaceLineEndings("\n").TrimEnd('\n');
        return new(Read("global-map@v1.txt"), Read("global-reduce@v1.txt"), Read("global-rate@v1.txt"), tokens);
    }

    public string MapTemplate => map;

    public string ReduceTemplate => reduce;

    public string RateTemplate => rate;

    /// <summary>A report as one map batch shows it, with handles numbered from <paramref name="firstHandle"/>.</summary>
    public static string RenderReport(CommunityReport report, int firstHandle, Dictionary<string, FindingRef>? handles = null)
    {
        var text = new StringBuilder();
        text.Append("Report: ").Append(Field(report.Title)).Append('\n');
        text.Append("Summary: ").Append(Field(report.Summary)).Append('\n');
        for (int i = 0; i < report.Findings.Count; i++)
        {
            var handle = $"F{firstHandle + i}";
            handles?.Add(handle, new FindingRef(report.CommunityId, i));
            text.Append(handle).Append(" | ").Append(Field(report.Findings[i].Summary)).Append(" | ")
                .Append(Field(report.Findings[i].Explanation)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The report measured for packing, with two-digit placeholder handles.</summary>
    public RenderedReport Measure(CommunityReport report) =>
        new(report.CommunityId, report.Level, report, tokens.Count(RenderReport(report, 10)) + 1);

    public (List<ChatMessage> Messages, string Text, Dictionary<string, FindingRef> Handles) RenderMap(MapBatch batch, string question)
    {
        var handles = new Dictionary<string, FindingRef>(StringComparer.Ordinal);
        var reports = new StringBuilder();
        foreach (var report in batch.Reports)
            reports.Append(RenderReport(report.Report, handles.Count + 1, handles)).Append('\n');
        var text = Fill(map, ("question", question.Trim()), ("reports", reports.ToString().TrimEnd('\n')));
        return ([new ChatMessage(ChatRole.User, text)], text, handles);
    }

    public List<ChatMessage> RenderReduce(string points, string question) =>
        [new(ChatRole.User, Fill(reduce, ("question", question.Trim()), ("points", points.TrimEnd('\n'))))];

    public List<ChatMessage> RenderRate(StoredReport report, string question) =>
        [new(ChatRole.User, Fill(rate, ("question", question.Trim()), ("title", Field(report.Report.Title)), ("summary", Field(report.Report.Summary))))];

    /// <summary>P for the map budget: the template and the question without any report.</summary>
    public int MapFixedTokens(string question) => tokens.Count(Fill(map, ("question", question.Trim()), ("reports", "")));

    public int ReduceFixedTokens(string question) => tokens.Count(Fill(reduce, ("question", question.Trim()), ("points", "")));

    private static string Fill(string template, params (string Key, string Value)[] values)
    {
        // Data placeholders last, so text inside data never fills a placeholder.
        foreach (var (key, value) in values.OrderBy(v => v.Key is "reports" or "points" or "summary" or "title" ? 1 : 0))
            template = template.Replace("{{" + key + "}}", value, StringComparison.Ordinal);
        return template;
    }

    /// <summary>One line of data that can't open or close a data block.</summary>
    public static string Field(string text) => Neutralize(text.ReplaceLineEndings(" ").Replace('|', '/'));

    public static string Neutralize(string text) => DataTag().Replace(text, m => "[" + m.Groups[1].Value + "]");

    [GeneratedRegex(@"<(/?\s*(?:reports|points|report|known|context)\s*)>", RegexOptions.IgnoreCase)]
    private static partial Regex DataTag();
}
