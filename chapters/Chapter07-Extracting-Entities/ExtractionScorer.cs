using System.Text.Json;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Extraction;

namespace Contoso.Atlas.Labs.Chapter07;

public sealed record LabelEntity(string Name, IReadOnlyList<string> Types, IReadOnlyList<string> Aliases);

public sealed record LabelRelationship(string Source, string Target);

public sealed record LabelledUnit(string UnitId, string DocumentId,
    IReadOnlyList<LabelEntity> Entities, IReadOnlyList<LabelRelationship> Relationships);

public sealed record LabelSet(string Description, string ChunkerVersion, int Size, int Overlap, int Seed,
    IReadOnlyList<LabelledUnit> Units);

public sealed record ExtractionScore(
    int ExtractedEntities, int CorrectEntities, int LabelledEntities, int FoundEntities,
    int ExtractedRelationships, int CorrectRelationships, int LabelledRelationships, int FoundRelationships,
    int DirectionErrors)
{
    public static readonly ExtractionScore Zero = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

    public double EntityPrecision => Ratio(CorrectEntities, ExtractedEntities);
    public double EntityRecall => Ratio(FoundEntities, LabelledEntities);
    public double RelationshipPrecision => Ratio(CorrectRelationships, ExtractedRelationships);
    public double RelationshipRecall => Ratio(FoundRelationships, LabelledRelationships);

    public static ExtractionScore operator +(ExtractionScore a, ExtractionScore b) => new(
        a.ExtractedEntities + b.ExtractedEntities, a.CorrectEntities + b.CorrectEntities,
        a.LabelledEntities + b.LabelledEntities, a.FoundEntities + b.FoundEntities,
        a.ExtractedRelationships + b.ExtractedRelationships, a.CorrectRelationships + b.CorrectRelationships,
        a.LabelledRelationships + b.LabelledRelationships, a.FoundRelationships + b.FoundRelationships,
        a.DirectionErrors + b.DirectionErrors);

    private static double Ratio(int a, int b) => b == 0 ? 0 : (double)a / b;
}

/// <summary>
/// Scores kept extractions against the labelled sample (Section 7.7). An extracted entity is correct when its name
/// matches a labelled name or accepted alias after case folding, trimming and whitespace collapsing, and its type is
/// one the label accepts. Relationships match on the ordered (source, target) pair under the same normalization; a
/// labelled pair that comes back reversed is a direction error, not a correct relationship.
/// </summary>
public static partial class ExtractionScorer
{
    public const string LabelFile = "extraction-sample.json";

    public static LabelSet Load(string labelsDirectory)
    {
        var path = Path.Combine(labelsDirectory, LabelFile);
        if (!File.Exists(path)) throw new LabUsageException($"Label file '{path}' doesn't exist.");
        return JsonSerializer.Deserialize<LabelSet>(File.ReadAllText(path), LabCorpus.Json)
               ?? throw new LabUsageException($"Label file '{path}' is empty.");
    }

    public static string Normalize(string? name) => Whitespace().Replace(name ?? "", " ").Trim().ToLowerInvariant();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static ExtractionScore Score(LabelledUnit label, ExtractionResult result)
    {
        // Every spelling of a labelled entity points at the label.
        var byName = new Dictionary<string, LabelEntity>(StringComparer.Ordinal);
        foreach (var entity in label.Entities)
            foreach (var spelling in entity.Aliases.Prepend(entity.Name))
                byName.TryAdd(Normalize(spelling), entity);

        var found = new HashSet<string>(StringComparer.Ordinal);
        int correct = 0;
        foreach (var e in result.Entities)
        {
            if (!byName.TryGetValue(Normalize(e.Name), out var match) || !match.Types.Contains(e.Type)) continue;
            correct++;
            found.Add(match.Name);
        }

        var pairs = label.Relationships.Select(r => (r.Source, r.Target)).ToHashSet();
        var foundPairs = new HashSet<(string, string)>();
        int correctRelationships = 0, reversed = 0;
        foreach (var r in result.Relationships)
        {
            if (!byName.TryGetValue(Normalize(r.Source), out var source) || !byName.TryGetValue(Normalize(r.Target), out var target))
                continue;
            if (pairs.Contains((source.Name, target.Name)))
            {
                correctRelationships++;
                foundPairs.Add((source.Name, target.Name));
            }
            else if (pairs.Contains((target.Name, source.Name)))
            {
                reversed++;
            }
        }

        return new ExtractionScore(result.Entities.Count, correct, label.Entities.Count, found.Count,
            result.Relationships.Count, correctRelationships, label.Relationships.Count, foundPairs.Count, reversed);
    }
}
