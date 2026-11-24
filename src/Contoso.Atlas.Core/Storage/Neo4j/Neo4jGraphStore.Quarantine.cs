using Neo4j.Driver;

namespace Contoso.Atlas.Core.Storage.Neo4j;

/// <summary>Chapter 20: withdrawing text units (quarantine) without deleting their document.</summary>
public sealed partial class Neo4jGraphStore
{
    public const string UnitDeletionCandidatesCypher = """
        MATCH (u:TextUnit) WHERE u.id IN $unitIds
        OPTIONAL MATCH (u)-[:MENTIONS]->(e:Entity)
        RETURN collect(DISTINCT u.id) AS gone, collect(DISTINCT e.id) AS candidates
        """;

    public const string StripUnitIdsCypher = """
        MATCH ()-[r:RELATED]->()
        WHERE any(id IN r.textUnitIds WHERE id IN $unitIds)
        SET r.textUnitIds = [id IN r.textUnitIds WHERE NOT id IN $unitIds]
        """;

    // The unit's vector lives on the node (Chapter 10), so it goes with it.
    public const string DeleteUnitsCypher = """
        MATCH (u:TextUnit) WHERE u.id IN $unitIds
        DETACH DELETE u
        """;

    public async Task<DeletionResult> DeleteTextUnitsAsync(IReadOnlyList<string> unitIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = unitIds.ToArray();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        return await session.ExecuteWriteAsync(async tx =>
        {
            var found = await (await tx.RunAsync(UnitDeletionCandidatesCypher, new { unitIds = ids })).SingleAsync();
            var gone = found["gone"].As<List<string>>();
            var candidates = found["candidates"].As<List<string>>();
            await (await tx.RunAsync(StripUnitIdsCypher, new { unitIds = ids })).ConsumeAsync();
            await (await tx.RunAsync(DeleteUnitsCypher, new { unitIds = ids })).ConsumeAsync();
            var orphans = await (await tx.RunAsync(OrphanedEntitiesCypher, new { candidates })).ToListAsync(r => r["id"].As<string>());
            var empty = await (await tx.RunAsync(OrphanedRelationshipsCypher)).ToListAsync(r =>
                new RelationshipKey(r["sourceId"].As<string>(), r["targetId"].As<string>(), r["kind"].As<string>()));
            return new DeletionResult("", [.. gone.Order(StringComparer.Ordinal)], orphans, empty);
        });
    }
}
