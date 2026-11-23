using System.ComponentModel;

namespace Contoso.Atlas.Core.Extraction;

public static class EntityTypes
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { "SERVICE", "TEAM", "PERSON", "VENDOR", "INCIDENT", "DECISION", "TECHNOLOGY" };
}

// ExtractionResult stays partial: Chapter 4's draft Validate() lives in ExtractionResult.Draft.cs.
public sealed record ExtractedEntity(
    [property: Description("Name as written in the excerpt")] string Name,
    [property: Description("One of the listed entity types, in capitals")] string Type,
    [property: Description("What the excerpt says about it, in one or two sentences")] string Description);

public sealed record ExtractedRelationship(
    [property: Description("Source entity name, as listed in entities")] string Source,
    [property: Description("Target entity name, as listed in entities")] string Target,
    [property: Description("How the two are related, according to the excerpt")] string Description,
    [property: Description("1 = implied, 10 = stated outright")] int Strength);

public sealed partial record ExtractionResult(
    List<ExtractedEntity> Entities,
    List<ExtractedRelationship> Relationships);
