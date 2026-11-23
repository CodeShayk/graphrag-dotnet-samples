namespace Contoso.Atlas.Core.Extraction;

public sealed partial record ExtractionResult
{
    /// <summary>
    /// Chapter 4's draft check (listed types, declared endpoints), kept so Chapter 4's lab and tests still run.
    /// From Chapter 7 the extractor validates with <see cref="ExtractionValidator"/>, which also needs the excerpt.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var names = Entities.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. Entities.Where(e => !EntityTypes.All.Contains(e.Type))
                .Select(e => $"Entity '{e.Name}' has type '{e.Type}', which is not in the list."),
            .. Relationships.Where(r => !names.Contains(r.Source) || !names.Contains(r.Target))
                .Select(r => $"Relationship '{r.Source}' -> '{r.Target}' names an entity you did not list."),
        ];
    }
}
