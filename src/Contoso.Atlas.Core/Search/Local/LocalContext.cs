using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;

namespace Contoso.Atlas.Core.Search.Local;

/// <summary>What a citation resolves to: a text unit's document, section paths and (for PDFs) pages.</summary>
public sealed record TextUnitRef(string TextUnitId, string DocumentId, IReadOnlyList<string> SectionPaths, int? FirstPage, int? LastPage)
{
    public static TextUnitRef Of(TextUnit unit) => new(unit.Id, unit.DocumentId, unit.SectionPaths, unit.FirstPage, unit.LastPage);
}

/// <summary>A cited handle resolved to a document a person can open.</summary>
public sealed record Citation(string Handle, string DocumentId, IReadOnlyList<string> SectionPaths, int? FirstPage, int? LastPage)
{
    public override string ToString()
    {
        var sections = SectionPaths.Count == 0 ? "-" : string.Join("; ", SectionPaths);
        var pages = FirstPage is null ? "p. -" : FirstPage == LastPage || LastPage is null ? $"p. {FirstPage}" : $"pp. {FirstPage}-{LastPage}";
        return $"{DocumentId} · {sections} · {pages}";
    }
}

/// <summary>What a refusal names: the seeds, the rows in each pool and the documents they came from.</summary>
public sealed record LocalSearched(IReadOnlyList<string> Seeds, int Entities, int Relationships, int Reports, int TextUnits,
    IReadOnlyList<string> Documents)
{
    public static LocalSearched Empty { get; } = new([], 0, 0, 0, 0, []);

    public override string ToString() =>
        $"seeds {string.Join(", ", Seeds)}; rows: {Entities} entities, {Relationships} relationships, {Reports} reports, " +
        $"{TextUnits} excerpts; documents: {(Documents.Count == 0 ? "none" : string.Join(", ", Documents))}";
}

/// <summary>Tokens each pool used, and the leftover that passed to text units.</summary>
public sealed record PoolTokens(int EntitiesAndRelationships, int Reports, int TextUnits, int Inherited);

/// <summary>Everything gathered for one question before the budget decides what fits.</summary>
public sealed record LocalCandidates(
    SeedResult Seeds, IReadOnlyList<RankedEdge> Edges, IReadOnlyDictionary<string, GraphEntity> Entities,
    IReadOnlyList<TextUnit> Units, IReadOnlyList<CommunityReport> Reports, int UnitsDroppedByAccess)
{
    /// <summary>Chapter 17: the fusion trace when the hybrid legs filled <see cref="Units"/>; null for Chapter 14's ranking.</summary>
    public Hybrid.HybridTrace? Fusion { get; init; }

    /// <summary>Chapter 20: entities, relationships and reports the caller's scope hid (derived visibility).</summary>
    public int HiddenByScope { get; init; }
}

/// <summary>The rendered context, its handle map and what went into each pool.</summary>
public sealed class LocalContext(string text, IReadOnlyDictionary<string, IReadOnlyList<TextUnitRef>> handles,
    LocalSearched searched, LocalBudget budget, PoolTokens used, IReadOnlyDictionary<string, GraphRelationship> relationships,
    IReadOnlyDictionary<string, string>? rows = null)
{
    /// <summary>Chapter 17: each citable handle (R and S) and the row text the model saw, for the citation gate.</summary>
    public IReadOnlyDictionary<string, string> Rows { get; } = rows ?? new Dictionary<string, string>();

    /// <summary>The documents in the order their excerpts entered the context (Chapter 18's ranking for local search).</summary>
    public IReadOnlyList<string> SourceDocuments { get; } =
        [.. handles.Where(h => h.Key.StartsWith('S')).OrderBy(h => int.Parse(h.Key[1..], CultureInfo.InvariantCulture))
                   .SelectMany(h => h.Value.Select(u => u.DocumentId)).Distinct(StringComparer.Ordinal)];

    public string Text => text;

    public LocalSearched Searched => searched;

    public LocalBudget Budget => budget;

    public PoolTokens Used => used;

    /// <summary>R handles to the relationships they render (the lab prints which dependency edges survived).</summary>
    public IReadOnlyDictionary<string, GraphRelationship> Relationships => relationships;

    public IReadOnlyCollection<string> Handles => [.. handles.Keys];

    /// <summary>S: the unit itself; R: its provenance units that are in context scope; anything else: none.</summary>
    public IReadOnlyList<TextUnitRef> UnitsFor(string handle) => handles.TryGetValue(handle, out var units) ? units : [];
}

/// <summary>
/// Ranks the text-unit and report pools (Section 14.2). Units: how many kept relationships each supports, then the rank
/// of the seed it mentions, then its own vector's similarity to the question. Reports: the leaf community of each seed,
/// by how many selected entities it contains.
/// </summary>
public static class LocalRanking
{
    public static IReadOnlyList<TextUnit> RankUnits(IReadOnlyList<TextUnit> units, IReadOnlyList<RankedEdge> edges,
        IReadOnlyList<MentionEdge> seedMentions, SeedResult seeds, IReadOnlyDictionary<string, double> unitSimilarity)
    {
        var supports = edges.SelectMany(e => e.Relationship.TextUnitIds).GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var seedRank = seeds.Seeds.Select((s, i) => (s.EntityId, i)).ToDictionary(p => p.EntityId, p => p.i, StringComparer.Ordinal);
        var bestSeed = seedMentions.Where(m => seedRank.ContainsKey(m.EntityId)).GroupBy(m => m.TextUnitId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(m => seedRank[m.EntityId]), StringComparer.Ordinal);
        return [.. units.DistinctBy(u => u.Id)
            .OrderByDescending(u => supports.GetValueOrDefault(u.Id))
            .ThenBy(u => bestSeed.TryGetValue(u.Id, out var r) ? r : int.MaxValue)
            .ThenByDescending(u => unitSimilarity.GetValueOrDefault(u.Id))
            .ThenBy(u => u.Id, StringComparer.Ordinal)];
    }

    /// <summary>The finest community holding each seed, ranked by how many selected entities it contains.</summary>
    public static IReadOnlyList<CommunityReport> RankReports(CommunityReportSet set, IEnumerable<string> seedIds,
        IReadOnlySet<string> selectedEntityIds)
    {
        var reports = set.Reports.ToDictionary(r => r.CommunityId, StringComparer.Ordinal);
        var leaves = new List<GraphCommunity>();
        foreach (var seed in seedIds)
        {
            var leaf = set.Communities.Where(c => c.EntityIds.Contains(seed))
                .OrderByDescending(c => c.Level).ThenBy(c => c.Id, CommunityIds.NaturalOrder).FirstOrDefault();
            if (leaf is not null && leaves.All(l => l.Id != leaf.Id)) leaves.Add(leaf);
        }
        return [.. leaves.Where(l => reports.ContainsKey(l.Id))
            .OrderByDescending(l => l.EntityIds.Count(selectedEntityIds.Contains))
            .ThenBy(l => l.Id, CommunityIds.NaturalOrder)
            .Select(l => reports[l.Id])];
    }
}

/// <summary>
/// Fills the budget (Section 14.3): the entity-and-relationship share takes pinned relationship rows, then entity rows
/// (seeds by similarity, then other reached entities by degree), then ranked relationships; reports take their share;
/// text units take theirs plus whatever the other two pools left, whole units only. Rows render in the prompt as
/// entities, relationships, reports, then excerpts, so the excerpts sit next to the question.
/// </summary>
public sealed partial class LocalContextBuilder(TokenCounter counter)
{
    public LocalContext Build(LocalCandidates c, LocalBudget budget)
    {
        var entityRows = new List<string>();
        var relRows = new List<string>();
        var reportRows = new List<string>();
        var sourceRows = new List<string>();
        var handles = new Dictionary<string, IReadOnlyList<TextUnitRef>>(StringComparer.Ordinal);
        var relationships = new Dictionary<string, GraphRelationship>(StringComparer.Ordinal);
        var unitsById = c.Units.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var documents = new SortedSet<string>(StringComparer.Ordinal);
        var rowText = new Dictionary<string, string>(StringComparer.Ordinal);

        // ---- entities and relationships share: pinned rows, entity rows, ranked relationships
        int used = 0;
        bool AddRelationship(GraphRelationship r)
        {
            var row = RelationshipRow(relRows.Count + 1, r, c.Entities);
            int cost = counter.Count(row);
            if (used + cost > budget.EntitiesAndRelationships) return false;
            used += cost;
            relRows.Add(row);
            var handle = $"R{relRows.Count}";
            relationships[handle] = r;
            rowText[handle] = row;
            var refs = r.TextUnitIds.Where(unitsById.ContainsKey).Select(id => TextUnitRef.Of(unitsById[id])).ToList();
            handles[handle] = refs;
            documents.UnionWith(refs.Select(u => u.DocumentId));
            return true;
        }

        bool full = false;
        foreach (var edge in c.Edges.Where(e => e.Pinned))
            if (!AddRelationship(edge.Relationship)) { full = true; break; }

        var seedOrder = c.Seeds.Seeds.OrderByDescending(s => s.Similarity).Select(s => s.EntityId).ToList();
        var others = c.Entities.Values.Where(e => !seedOrder.Contains(e.Id))
            .OrderByDescending(e => e.Degree).ThenBy(e => e.Id, StringComparer.Ordinal).Select(e => e.Id);
        foreach (var id in full ? Enumerable.Empty<string>() : seedOrder.Concat(others))
        {
            if (!c.Entities.TryGetValue(id, out var e)) continue;
            var row = $"E{entityRows.Count + 1} | {Field(e.Name)} | {e.Type} | {Field(e.Description)}";
            int cost = counter.Count(row);
            if (used + cost > budget.EntitiesAndRelationships) { full = true; break; }
            used += cost;
            entityRows.Add(row);
        }
        if (!full)
            foreach (var edge in c.Edges.Where(e => !e.Pinned))
                if (!AddRelationship(edge.Relationship)) break;
        int erLeft = budget.EntitiesAndRelationships - used;

        // ---- community reports share (background only)
        int reportsUsed = 0;
        foreach (var report in c.Reports)
        {
            var row = $"C{reportRows.Count + 1} | {Field(report.Title)} | {Field(report.Summary)}";
            int cost = counter.Count(row);
            if (reportsUsed + cost > budget.Reports) break;
            reportsUsed += cost;
            reportRows.Add(row);
        }
        int reportsLeft = budget.Reports - reportsUsed;

        // ---- text units: their share plus what the other pools left; whole units only
        int unitBudget = budget.TextUnits + erLeft + reportsLeft;
        int unitsUsed = 0;
        foreach (var unit in c.Units)
        {
            var row = $"S{sourceRows.Count + 1} | {unit.DocumentId} | {Field(string.Join("; ", unit.SectionPaths))}\n{Neutralize(UnitText.Body(unit.Text))}";
            int cost = counter.Count(row);
            if (unitsUsed + cost > unitBudget) break;
            unitsUsed += cost;
            sourceRows.Add(row);
            handles[$"S{sourceRows.Count}"] = [TextUnitRef.Of(unit)];
            rowText[$"S{sourceRows.Count}"] = row;
            documents.Add(unit.DocumentId);
        }

        var text = new StringBuilder();
        if (entityRows.Count > 0) text.Append("Entities\n").AppendJoin('\n', entityRows).Append('\n');
        if (relRows.Count > 0) text.Append("Relationships\n").AppendJoin('\n', relRows).Append('\n');
        if (reportRows.Count > 0) text.Append("Reports\n").AppendJoin('\n', reportRows).Append('\n');
        if (sourceRows.Count > 0) text.Append("Sources\n").AppendJoin("\n\n", sourceRows).Append('\n');

        var searched = new LocalSearched([.. c.Seeds.Seeds.Select(s => s.EntityId)], entityRows.Count, relRows.Count,
            reportRows.Count, sourceRows.Count, [.. documents]);
        return new LocalContext(text.ToString().TrimEnd('\n'), handles, searched, budget,
            new PoolTokens(used, reportsUsed, unitsUsed, erLeft + reportsLeft), relationships, rowText);
    }

    /// <summary>"R4 | PaymentsGateway -> Fabrikam Payments | description", with "OWNS from 2025-07-01, open" when dated.</summary>
    public static string RelationshipRow(int number, GraphRelationship r, IReadOnlyDictionary<string, GraphEntity> entities)
    {
        string Name(string id) => entities.TryGetValue(id, out var e) ? Field(e.Name) : id;
        var dates = r.Kind == "" && r.ValidFrom is null && r.ValidTo is null ? ""
            : $" | {(r.Kind == "" ? "" : r.Kind + " ")}from {Date(r.ValidFrom)}{(r.ValidTo is null ? ", open" : $" to {Date(r.ValidTo)}")}";
        return $"R{number} | {Name(r.SourceId)} -> {Name(r.TargetId)}{dates} | {Field(r.Description)}";
    }

    private static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown";

    /// <summary>One line of field text that can't open or close the context block.</summary>
    public static string Field(string text) => Neutralize(text.ReplaceLineEndings(" ").Replace('|', '/'));

    /// <summary>Copies of the &lt;context&gt; tags inside data become [context] (Chapter 7's spotlighting).</summary>
    public static string Neutralize(string text) => ContextTag().Replace(text, m => "[" + m.Groups[1].Value + "]");

    [GeneratedRegex(@"<(/?\s*context\s*)>", RegexOptions.IgnoreCase)]
    private static partial Regex ContextTag();
}
