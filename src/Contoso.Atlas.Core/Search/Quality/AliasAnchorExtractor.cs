using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search.Hybrid;

namespace Contoso.Atlas.Core.Search.Quality;

/// <summary>
/// Anchors from the corpus's identifier forms (Listing 17.2's regular expression) and from resolved entities: any alias
/// row's alias or canonical name in the text. Each entity anchor carries the canonical name and every alias the table
/// stores for it, so "RouteOptimizer" is supported by a passage that says "ROS". An alias that reaches two entities in
/// different scopes (ROS) is one anchor whose surfaces cover both, because a question or sentence has no document
/// scope. Extra entity names (the graph's own names) can be supplied; each is its own surface.
/// </summary>
public sealed class AliasAnchorExtractor : IAnchorExtractor
{
    private readonly AliasTable _aliases;
    private readonly Dictionary<string, List<string>> _surfacesById = new(StringComparer.Ordinal);
    private readonly List<(string Name, string EntityId)> _canonicalNames = [];

    public AliasAnchorExtractor(AliasTable aliases, IEnumerable<(string EntityId, string Name)>? entityNames = null)
    {
        _aliases = aliases;
        foreach (var row in aliases.Rows)
        {
            var id = EntityNameNormalizer.EntityId(row.Type, row.Canonical);
            var list = Surfaces(id);
            if (!list.Contains(row.Canonical, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(row.Canonical);
                _canonicalNames.Add((row.Canonical, id));
            }
            if (!list.Contains(row.Alias, StringComparer.OrdinalIgnoreCase)) list.Add(row.Alias);
        }
        foreach (var (id, name) in entityNames ?? [])
            if (!Surfaces(id).Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                Surfaces(id).Add(name);
                _canonicalNames.Add((name, id));
            }
    }

    private List<string> Surfaces(string id) =>
        _surfacesById.TryGetValue(id, out var list) ? list : _surfacesById[id] = [];

    public IReadOnlyList<Anchor> In(string text)
    {
        var anchors = new List<Anchor>();
        foreach (var id in KeywordQuery.Identifiers(text))
            anchors.Add(new Anchor(id, [id]));

        // Alias rows: one anchor per matched alias, covering every entity it can mean.
        var byAlias = _aliases.CandidatesIn(text).GroupBy(c => c.Surface, StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in byAlias)
        {
            var surfaces = g.SelectMany(c => Surfaces(c.EntityId)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            anchors.Add(new Anchor(g.Key, surfaces));
            covered.UnionWith(g.Select(c => c.EntityId));
        }

        // Canonical and graph names written out in full.
        foreach (var (name, id) in _canonicalNames)
            if (!covered.Contains(id) && Anchors.ContainsWord(text, name))
            {
                anchors.Add(new Anchor(name, Surfaces(id)));
                covered.Add(id);
            }
        return anchors;
    }
}

/// <summary>Splits an answer into sentences: line by line, then after ., ! or ? before a capital, digit or quote.</summary>
public static partial class Sentences
{
    public static IReadOnlyList<string> Split(string text) =>
        [.. text.ReplaceLineEndings("\n").Split('\n')
            .SelectMany(line => Boundary().Split(line.Trim()))
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)];

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[\p{Lu}\p{N}""(*-])")]
    private static partial Regex Boundary();
}
