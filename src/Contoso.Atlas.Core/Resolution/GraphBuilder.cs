using Contoso.Atlas.Core.Llm;
using System.Globalization;
using Contoso.Atlas.Core.Chunking;

namespace Contoso.Atlas.Core.Resolution;

/// <summary>A canonical entity: one description, its spellings, degree, provenance, injection flag and the union of its sources' ACL groups.</summary>
public sealed record GraphEntity(
    string Id, string Name, string Type, string Description, IReadOnlyList<string> Names, int Degree,
    IReadOnlyList<string> AclGroups, bool Flagged, IReadOnlyList<string> TextUnitIds, IReadOnlyList<string> DocumentIds,
    int Mentions)
{
    /// <summary>Chapter 20: a mixed entity's description summarized from its eng-all mentions only.</summary>
    public string? ScopedDescription { get; init; }
}

/// <summary>
/// A RELATED edge keyed by (source, target, kind). Kind is the empty string for extracted links and OWNS, LEADS or
/// MEMBER_OF for dated relationships, which carry stated (validFrom/validTo) and observed dates.
/// </summary>
public sealed record GraphRelationship(
    string SourceId, string TargetId, string Kind, string Description, double Weight, IReadOnlyList<string> TextUnitIds,
    IReadOnlyList<string> AclGroups, bool Flagged, DateOnly? ValidFrom = null, DateOnly? ValidTo = null,
    bool ValidToInferred = false, DateOnly? ObservedFrom = null, DateOnly? ObservedTo = null)
{
    /// <summary>Chapter 20: a mixed relationship's description from its eng-all provenance only.</summary>
    public string? ScopedDescription { get; init; }

    /// <summary>Chapter 20: the weight recomputed from eng-all mentions only, without a model call.</summary>
    public double? ScopedWeight { get; init; }
}

public sealed record ResolvedGraph(
    IReadOnlyList<GraphEntity> Entities, IReadOnlyList<GraphRelationship> Relationships, int UnresolvedClaims);

/// <summary>
/// Builds the resolved graph from resolved mentions: one summarized description per entity and relationship, weights
/// summed over distinct text units with overlap re-reads counted once, dated relationships from TRUE claims with
/// inferred interval ends, degree over all relationships, flags and aclGroups carried from every source.
/// </summary>
public sealed class GraphBuilder(DescriptionSummarizer summarizer)
{
    /// <summary>A claim supported by one unit counts as a relationship stated outright (strength 10) in that unit.</summary>
    public const int ClaimStrength = 10;

    public async Task<ResolvedGraph> BuildAsync(IReadOnlyList<ExtractedUnit> units, IReadOnlyList<Mention> mentions,
        AliasTable aliases, CancellationToken ct)
    {
        var unitById = units.ToDictionary(u => u.UnitId);
        var byUnit = mentions.ToLookup(m => m.TextUnitId);

        // ---- Relationships, re-keyed to canonical ids.
        var relationshipMentions = new List<RelationshipMention>();
        foreach (var unit in units)
        {
            var names = NameIndex(byUnit[unit.UnitId]);
            foreach (var r in unit.Result.Relationships)
            {
                if (names.GetValueOrDefault(r.Source.Trim()) is not { } source || names.GetValueOrDefault(r.Target.Trim()) is not { } target)
                    continue;
                relationshipMentions.Add(new RelationshipMention(source, target, r.Description ?? "", r.Strength,
                    unit.UnitId, unit.DocumentId, unit.ChunkIndex, unit.Flags.Count > 0));
            }
        }
        // Chapter 20 (Listing 20.5): relationships touching a person survive only as dated roles.
        relationshipMentions.RemoveAll(m => !PersonPolicy.Keep(new GraphRelationship(m.SourceId, m.TargetId, "", "", 0, [], [], false), TypeOf));
        var resolved = RelationshipAggregator.Aggregate(relationshipMentions, (a, b) => ReadTwice(a, b, unitById, byUnit)).ToList();

        var relationships = new List<GraphRelationship>();
        foreach (var r in resolved.OrderBy(r => r.SourceId, StringComparer.Ordinal).ThenBy(r => r.TargetId, StringComparer.Ordinal))
        {
            using var relationshipScope = CacheScope.Begin(CacheScope.Summary($"{r.SourceId}|{r.TargetId}|"));   // Chapter 20
            var description = await summarizer.SummarizeAsync($"{r.SourceId} -> {r.TargetId}", "relationship", r.Descriptions, ct);
            var groups = AclGroups(r.Provenance, unitById);
            string? scoped = null;
            if (Security.DerivedVisibility.Classify(groups) == Security.Exposure.Mixed)   // Chapter 20: the scoped variant
                scoped = await summarizer.SummarizeAsync($"{r.SourceId} -> {r.TargetId}", "relationship",
                    [.. relationshipMentions.Where(m => (m.SourceId, m.TargetId) == (r.SourceId, r.TargetId) || (m.SourceId, m.TargetId) == (r.TargetId, r.SourceId))
                        .Where(m => SharedUnit(m.TextUnitId, unitById)).Select(m => m.Description).Where(d => d.Length > 0).Distinct()], ct);
            relationships.Add(new GraphRelationship(r.SourceId, r.TargetId, "", description, r.Weight,
                [.. r.Provenance.Order(StringComparer.Ordinal)], groups, r.Flagged)
            {
                ScopedDescription = scoped,
                ScopedWeight = scoped is null ? null : ScopedWeight(relationshipMentions, r.SourceId, r.TargetId, unitById),
            });
        }

        // ---- Dated relationships from TRUE claims.
        var entityIds = mentions.Select(m => m.CanonicalId).ToHashSet(StringComparer.Ordinal);
        var originalToCanonical = mentions.GroupBy(m => m.OriginalId)
            .ToDictionary(g => g.Key, g => g.GroupBy(m => m.CanonicalId).OrderByDescending(c => c.Count()).First().Key);
        var claims = new List<(string Source, string Target, string Kind, ClaimEvidence Evidence)>();
        int unresolved = 0;
        foreach (var unit in units)
        {
            var names = NameIndex(byUnit[unit.UnitId]);
            foreach (var record in unit.Claims.Where(c => c.Claim.Status == "TRUE"))
            {
                var (subjectTypes, objectTypes) = record.Claim.Type switch
                {
                    "OWNS" => (new[] { "TEAM" }, new[] { "SERVICE" }),
                    "LEADS" => (["PERSON"], ["SERVICE", "TEAM"]),
                    _ => (["PERSON"], new[] { "TEAM" }),
                };
                var source = Lookup(record.Claim.Subject, subjectTypes, unit.DocumentId, names, aliases, originalToCanonical, entityIds);
                var target = Lookup(record.Claim.Object, objectTypes, unit.DocumentId, names, aliases, originalToCanonical, entityIds);
                if (source is null || target is null || source == target) { unresolved++; continue; }
                claims.Add((source, target, record.Claim.Type, new ClaimEvidence(unit.UnitId, record.DocumentDate,
                    ParseDate(record.Claim.StartDate), ParseDate(record.Claim.EndDate), record.Claim.Description, unit.Flags.Count > 0)));
            }
        }

        var dated = claims.GroupBy(c => (c.Source, c.Target, c.Kind)).Select(g => new DatedRelationship(
                g.Key.Source, g.Key.Target, g.Key.Kind,
                g.Min(c => c.Evidence.Start), g.Max(c => c.Evidence.End), false,
                g.Min(c => c.Evidence.DocumentDate), g.Max(c => c.Evidence.DocumentDate),
                g.Select(c => c.Evidence.UnitId).Distinct().Count() * ClaimStrength,
                g.Select(c => c.Evidence.UnitId).ToHashSet(StringComparer.Ordinal)))
            .ToList();
        foreach (var d in Timelines.CloseIntervals(dated).OrderBy(d => d.SourceId, StringComparer.Ordinal)
                     .ThenBy(d => d.TargetId, StringComparer.Ordinal).ThenBy(d => d.Kind, StringComparer.Ordinal))
        {
            var evidence = claims.Where(c => (c.Source, c.Target, c.Kind) == (d.SourceId, d.TargetId, d.Kind)).Select(c => c.Evidence).ToList();
            using var datedScope = CacheScope.Begin(CacheScope.Summary($"{d.SourceId}|{d.TargetId}|{d.Kind}"));   // Chapter 20
            var description = await summarizer.SummarizeAsync($"{d.SourceId} {d.Kind} {d.TargetId}", "relationship",
                [.. evidence.Select(e => e.Description)], ct);
            relationships.Add(new GraphRelationship(d.SourceId, d.TargetId, d.Kind, description, d.Weight,
                [.. d.Provenance.Order(StringComparer.Ordinal)], AclGroups(d.Provenance, unitById), evidence.Any(e => e.Flagged),
                d.ValidFrom, d.ValidTo, d.ValidToInferred, d.ObservedFrom, d.ObservedTo));
        }

        // ---- Entities, with degree counted once over every relationship, in either direction.
        var neighbours = relationships.SelectMany(r => new[] { (r.SourceId, r.TargetId), (r.TargetId, r.SourceId) })
            .GroupBy(p => p.Item1).ToDictionary(g => g.Key, g => g.Select(p => p.Item2).Distinct().Count());
        var entities = new List<GraphEntity>();
        foreach (var group in mentions.GroupBy(m => m.CanonicalId).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var list = group.ToList();
            var name = aliases.CanonicalName(group.Key)
                       ?? list.Where(m => EntityNameNormalizer.EntityId(m.Type, m.Name) == group.Key).Select(m => m.Name)
                              .GroupBy(n => n).OrderByDescending(n => n.Count()).ThenBy(n => n.Key, StringComparer.Ordinal).FirstOrDefault()?.Key
                       ?? EntityResolver.DisplayName(list);
            var type = group.Key[..group.Key.IndexOf(':')].ToUpperInvariant();
            using var entityScope = CacheScope.Begin(CacheScope.Summary(group.Key));   // Chapter 20: evictable by entity id
            // Chapter 20: people get no summarized profile; name, type and aliases still embed for seeding.
            var description = PersonPolicy.SummarizeDescription(type)
                ? await summarizer.SummarizeAsync(name, type, [.. list.Select(m => m.Description).Where(d => d.Length > 0)], ct)
                : "";
            var unitIds = list.Select(m => m.TextUnitId).ToHashSet(StringComparer.Ordinal);
            var groups = AclGroups(unitIds, unitById);
            string? scoped = null;
            if (PersonPolicy.SummarizeDescription(type) && Security.DerivedVisibility.Classify(groups) == Security.Exposure.Mixed)
                scoped = await summarizer.SummarizeAsync(name, type,
                    [.. list.Where(m => SharedUnit(m.TextUnitId, unitById)).Select(m => m.Description).Where(d => d.Length > 0)], ct);
            entities.Add(new GraphEntity(group.Key, name, type, description,
                [.. list.Select(m => m.Name).Distinct().Order(StringComparer.Ordinal)],
                neighbours.GetValueOrDefault(group.Key), groups, list.Any(m => m.Flagged),
                [.. unitIds.Order(StringComparer.Ordinal)],
                [.. list.Select(m => m.DocumentId).Distinct().Order(StringComparer.Ordinal)], list.Count) { ScopedDescription = scoped });
        }

        return new ResolvedGraph(entities, relationships, unresolved);
    }

    private sealed record ClaimEvidence(string UnitId, DateOnly? DocumentDate, DateOnly? Start, DateOnly? End, string Description, bool Flagged);

    /// <summary>
    /// The overlap correction: the later of two adjacent units in one document re-read the fact when it carries
    /// overlap and both endpoint names occur inside that overlap prefix.
    /// </summary>
    public static bool ReadTwice(RelationshipMention previous, RelationshipMention current,
        IReadOnlyDictionary<string, ExtractedUnit> units, ILookup<string, Mention> mentionsByUnit)
    {
        if (previous.DocumentId != current.DocumentId || current.ChunkIndex != previous.ChunkIndex + 1) return false;
        if (!units.TryGetValue(current.TextUnitId, out var unit) || unit.OverlapTokens <= 0) return false;

        var prefix = UnitText.Body(unit.Text).Split("\n\n")[0];
        bool Named(string id) => mentionsByUnit[current.TextUnitId].Where(m => m.CanonicalId == id)
            .Any(m => prefix.Contains(m.Name, StringComparison.OrdinalIgnoreCase));
        return Named(current.SourceId) && Named(current.TargetId);
    }

    private static Dictionary<string, string> NameIndex(IEnumerable<Mention> mentions)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mentions) index.TryAdd(m.Name.Trim(), m.CanonicalId);
        return index;
    }

    private static string? Lookup(string name, string[] types, string documentId, Dictionary<string, string> names,
        AliasTable aliases, Dictionary<string, string> originalToCanonical, HashSet<string> entityIds)
    {
        if (names.TryGetValue(name.Trim(), out var id)) return id;
        foreach (var type in types)
        {
            var original = EntityNameNormalizer.EntityId(type, name);
            var candidate = aliases.Resolve(original, documentId) ?? originalToCanonical.GetValueOrDefault(original) ?? original;
            if (entityIds.Contains(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Chapter 20: the aggregator's weight over eng-all mentions only (each unit's strongest mention, summed as Listing
    /// 8.10 sums them, without its read-twice discount), so a scoped relationship row doesn't rank by restricted evidence.
    /// </summary>
    public static double ScopedWeight(IEnumerable<RelationshipMention> mentions, string source, string target,
        IReadOnlyDictionary<string, ExtractedUnit> units) =>
        mentions.Where(m => (m.SourceId, m.TargetId) == (source, target) || (m.SourceId, m.TargetId) == (target, source))
            .Where(m => SharedUnit(m.TextUnitId, units))
            .GroupBy(m => m.TextUnitId).Sum(g => g.Max(m => m.Strength));

    private static string TypeOf(string entityId) => entityId[..Math.Max(0, entityId.IndexOf(':'))].ToUpperInvariant();

    private static bool SharedUnit(string unitId, IReadOnlyDictionary<string, ExtractedUnit> units) =>
        units.TryGetValue(unitId, out var u) && u.AclGroup == Security.DerivedVisibility.EngAll;

    private static IReadOnlyList<string> AclGroups(IEnumerable<string> unitIds, IReadOnlyDictionary<string, ExtractedUnit> units) =>
        [.. unitIds.Where(units.ContainsKey).Select(u => units[u].AclGroup).Distinct().Order(StringComparer.Ordinal)];

    private static DateOnly? ParseDate(string? value) =>
        value is not null && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
