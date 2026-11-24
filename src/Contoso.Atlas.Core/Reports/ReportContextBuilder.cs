using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Reports;

/// <summary>
/// The rendered &lt;community&gt; block and the handle maps the citation check needs: R handles to relationships,
/// S handles to substituted child reports, and the E handles that were supplied but aren't citable.
/// </summary>
public sealed record ReportContext(
    string Text, bool Trimmed, int Tokens,
    IReadOnlyDictionary<string, GraphRelationship> Relationships,
    IReadOnlyDictionary<string, CommunityReport> SubReports,
    IReadOnlySet<string> EntityHandles);

/// <summary>
/// Renders E, R and S rows, neutralizes &lt;community&gt; tags inside field text and keeps the handle maps. Row costs
/// are tiktoken counts; the block's fixed lines are counted once up front.
/// </summary>
public sealed partial class ContextRows
{
    private readonly TokenCounter _counter;
    private readonly List<string> _entityRows = [];
    private readonly List<string> _relationshipRows = [];
    private readonly List<string> _reportRows = [];
    private readonly HashSet<string> _described = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GraphRelationship> _relationships = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CommunityReport> _subReports = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entityHandles = new(StringComparer.Ordinal);
    private int _pendingEntities;

    public ContextRows(TokenCounter counter)
    {
        _counter = counter;
        Tokens = counter.Count("<community>\nEntities\nRelationships\nReports\n</community>");
    }

    public int Tokens { get; private set; }

    public bool Describes(string entityId) => _described.Contains(entityId);

    /// <summary>An E row under the next free handle; handles are committed by <see cref="Add"/> or <see cref="AddEntity"/>.</summary>
    public string EntityRow(GraphEntity e) =>
        $"E{_entityRows.Count + ++_pendingEntities} | {Field(e.Name)} | {e.Type} | {Field(e.Description)}";

    public string RelationshipRow(GraphRelationship r, IReadOnlyDictionary<string, GraphEntity> byId)
    {
        var dates = r.Kind == "" && r.ValidFrom is null && r.ValidTo is null
            ? ""
            : $" | {(r.Kind == "" ? "" : r.Kind + " ")}from {Date(r.ValidFrom)} to {(r.ValidTo is null ? "open" : Date(r.ValidTo))}";
        return $"R{_relationshipRows.Count + 1} | {Field(byId[r.SourceId].Name)} -> {Field(byId[r.TargetId].Name)}{dates} | {Field(r.Description)}";
    }

    /// <summary>A substituted child report: title, summary and finding summaries.</summary>
    public string ReportRow(CommunityReport report) =>
        $"S{_reportRows.Count + 1} | {Field(report.Title)} | {Field(report.Summary)} | findings: " +
        string.Join("; ", report.Findings.Select(f => Field(f.Summary)));

    public void Add(IReadOnlyList<string> newIds, IReadOnlyList<string> entityRows, string relRow, GraphRelationship r, int cost)
    {
        for (int i = 0; i < newIds.Count; i++) CommitEntity(newIds[i], entityRows[i]);
        _relationshipRows.Add(relRow);
        _relationships[$"R{_relationshipRows.Count}"] = r;
        _pendingEntities = 0;
        Tokens += cost;
    }

    public void AddEntity(string entityId, string row, int cost)
    {
        CommitEntity(entityId, row);
        _pendingEntities = 0;
        Tokens += cost;
    }

    public void AddReport(CommunityReport report, string row, int cost)
    {
        _reportRows.Add(row);
        _subReports[$"S{_reportRows.Count}"] = report;
        Tokens += cost;
    }

    public ReportContext Finish(bool trimmed)
    {
        var text = new StringBuilder("<community>\n");
        if (_entityRows.Count > 0) text.Append("Entities\n").AppendJoin('\n', _entityRows).Append('\n');
        if (_relationshipRows.Count > 0) text.Append("Relationships\n").AppendJoin('\n', _relationshipRows).Append('\n');
        if (_reportRows.Count > 0) text.Append("Reports\n").AppendJoin('\n', _reportRows).Append('\n');
        text.Append("</community>");
        return new ReportContext(text.ToString(), trimmed, Tokens, _relationships, _subReports, _entityHandles);
    }

    private void CommitEntity(string entityId, string row)
    {
        _entityRows.Add(row);
        _described.Add(entityId);
        _entityHandles.Add($"E{_entityRows.Count}");
    }

    private static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown";

    /// <summary>One line of field text that can't open or close the community block (Chapter 7's spotlighting).</summary>
    public static string Field(string text) =>
        CommunityTag().Replace(text.ReplaceLineEndings(" ").Replace('|', '/'), m => "[" + m.Groups[1].Value + "]");

    [GeneratedRegex(@"<(/?\s*community\s*)>", RegexOptions.IgnoreCase)]
    private static partial Regex CommunityTag();
}

/// <summary>Ranks a community's rows by degree and fills the report context to a token budget (Section 12.2).</summary>
public sealed class ReportContextBuilder(TokenCounter counter)
{
    public ReportContext Build(IReadOnlyList<GraphEntity> entities,
        IReadOnlyList<GraphRelationship> relationships, int budget)
    {
        var byId = entities.ToDictionary(e => e.Id);
        var ranked = relationships
            .Where(r => byId.ContainsKey(r.SourceId) && byId.ContainsKey(r.TargetId))
            .OrderByDescending(r => byId[r.SourceId].Degree + byId[r.TargetId].Degree)
            .ThenByDescending(r => r.Weight)
            .ThenBy(r => r.SourceId, StringComparer.Ordinal)   // stable order keeps the cache key stable
            .ThenBy(r => r.TargetId, StringComparer.Ordinal);

        var rows = new ContextRows(counter);
        foreach (var r in ranked)
        {
            var newIds = new[] { r.SourceId, r.TargetId }.Where(id => !rows.Describes(id)).ToList();
            var entityRows = newIds.Select(id => rows.EntityRow(byId[id])).ToList();
            var relRow = rows.RelationshipRow(r, byId);
            int cost = entityRows.Sum(counter.Count) + counter.Count(relRow);
            if (rows.Tokens + cost > budget) return rows.Finish(trimmed: true);
            rows.Add(newIds, entityRows, relRow, r, cost);       // assigns E and R handles
        }
        return AddLeftoverEntities(rows, entities, budget);
    }

    /// <summary>
    /// A parent's context with its largest children's reports substituted: the S rows go in first, then the remaining
    /// raw rows (cross-child relationships with their endpoint descriptions, and members outside the substituted
    /// children) ranked and filled exactly as in the three-argument overload.
    /// </summary>
    public ReportContext Build(IReadOnlyList<GraphEntity> entities,
        IReadOnlyList<GraphRelationship> relationships, IReadOnlyList<CommunityReport> subReports, int budget)
    {
        var rows = new ContextRows(counter);
        foreach (var report in subReports)
        {
            var row = rows.ReportRow(report);
            int cost = counter.Count(row);
            if (rows.Tokens + cost > budget) return rows.Finish(trimmed: true);
            rows.AddReport(report, row, cost);
        }

        var byId = entities.ToDictionary(e => e.Id);
        var ranked = relationships
            .Where(r => byId.ContainsKey(r.SourceId) && byId.ContainsKey(r.TargetId))
            .OrderByDescending(r => byId[r.SourceId].Degree + byId[r.TargetId].Degree)
            .ThenByDescending(r => r.Weight)
            .ThenBy(r => r.SourceId, StringComparer.Ordinal)
            .ThenBy(r => r.TargetId, StringComparer.Ordinal);
        foreach (var r in ranked)
        {
            var newIds = new[] { r.SourceId, r.TargetId }.Where(id => !rows.Describes(id)).ToList();
            var entityRows = newIds.Select(id => rows.EntityRow(byId[id])).ToList();
            var relRow = rows.RelationshipRow(r, byId);
            int cost = entityRows.Sum(counter.Count) + counter.Count(relRow);
            if (rows.Tokens + cost > budget) return rows.Finish(trimmed: true);
            rows.Add(newIds, entityRows, relRow, r, cost);
        }
        return AddLeftoverEntities(rows, entities, budget);
    }

    // Entities with no relationship inside the community go in last, by degree, under the same budget test.
    private ReportContext AddLeftoverEntities(ContextRows rows, IReadOnlyList<GraphEntity> entities, int budget)
    {
        foreach (var e in entities.Where(e => !rows.Describes(e.Id))
                     .OrderByDescending(e => e.Degree).ThenBy(e => e.Id, StringComparer.Ordinal))
        {
            var row = rows.EntityRow(e);
            int cost = counter.Count(row);
            if (rows.Tokens + cost > budget) return rows.Finish(trimmed: true);
            rows.AddEntity(e.Id, row, cost);
        }
        return rows.Finish(trimmed: false);
    }
}
