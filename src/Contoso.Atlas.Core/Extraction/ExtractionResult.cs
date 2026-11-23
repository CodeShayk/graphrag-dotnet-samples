namespace Contoso.Atlas.Core.Extraction;

// Chapter 4's draft extraction records. They are partial so Chapter 7 can extend the contract
// (more members, stricter validation) in its own files without changing these declarations.
public sealed partial record ExtractedEntity(string Name, string Type, string Description);
public sealed partial record ExtractedRelationship(string Source, string Target, string Description, int Strength);
public sealed partial record ExtractionResult(List<ExtractedEntity> Entities, List<ExtractedRelationship> Relationships)
{
    private static readonly HashSet<string> Types =
        ["SERVICE", "TEAM", "PERSON", "VENDOR", "INCIDENT", "DECISION", "TECHNOLOGY"];

    public IReadOnlyList<string> Validate()
    {
        var names = Entities.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. Entities.Where(e => !Types.Contains(e.Type))
                .Select(e => $"Entity '{e.Name}' has type '{e.Type}', which is not in the list."),
            .. Relationships.Where(r => !names.Contains(r.Source) || !names.Contains(r.Target))
                .Select(r => $"Relationship '{r.Source}' -> '{r.Target}' names an entity you did not list."),
        ];
    }
}
