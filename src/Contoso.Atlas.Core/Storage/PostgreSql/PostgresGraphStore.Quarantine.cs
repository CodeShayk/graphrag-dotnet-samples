using Npgsql;

namespace Contoso.Atlas.Core.Storage.PostgreSql;

/// <summary>Chapter 20: withdrawing text units (quarantine) without deleting their document.</summary>
public sealed partial class PostgresGraphStore
{
    public const string UnitDeletionCandidatesSql = """
        SELECT u.id, m.entity_id
        FROM text_units u
        LEFT JOIN mentions m ON m.text_unit_id = u.id
        WHERE u.id = ANY (@unit_ids);
        """;

    // The unit's vector is a column of its row (Chapter 10), so it goes with it.
    public const string DeleteUnitsSql = """
        CREATE TEMP TABLE gone ON COMMIT DROP AS
          SELECT id FROM text_units WHERE id = ANY (@unit_ids);
        UPDATE relationships
           SET text_unit_ids = ARRAY(SELECT x FROM unnest(text_unit_ids) AS x
                                     WHERE x NOT IN (SELECT id FROM gone))
         WHERE text_unit_ids && ARRAY(SELECT id FROM gone);
        DELETE FROM mentions WHERE text_unit_id IN (SELECT id FROM gone);
        DELETE FROM text_units WHERE id IN (SELECT id FROM gone);
        """;

    public async Task<DeletionResult> DeleteTextUnitsAsync(IReadOnlyList<string> unitIds, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var ids = unitIds.ToArray();

        var gone = new SortedSet<string>(StringComparer.Ordinal);
        var candidates = new SortedSet<string>(StringComparer.Ordinal);
        await using (var find = new NpgsqlCommand(UnitDeletionCandidatesSql, conn, tx))
        {
            find.Parameters.AddWithValue("unit_ids", ids);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                gone.Add(reader.GetString(0));
                if (!reader.IsDBNull(1)) candidates.Add(reader.GetString(1));
            }
        }
        await using (var delete = new NpgsqlCommand(DeleteUnitsSql, conn, tx))
        {
            delete.Parameters.AddWithValue("unit_ids", ids);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        var orphans = new List<string>();
        await using (var orphaned = new NpgsqlCommand(OrphanedEntitiesSql, conn, tx))
        {
            orphaned.Parameters.AddWithValue("candidates", candidates.ToArray());
            await using var reader = await orphaned.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) orphans.Add(reader.GetString(0));
        }
        var empty = new List<RelationshipKey>();
        await using (var emptied = new NpgsqlCommand(OrphanedRelationshipsSql, conn, tx))
        {
            await using var reader = await emptied.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                empty.Add(new RelationshipKey(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        await tx.CommitAsync(cancellationToken);
        return new DeletionResult("", [.. gone], orphans, empty);
    }
}
