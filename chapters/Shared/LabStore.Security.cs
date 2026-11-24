using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Neo4j.Driver;

namespace Contoso.Atlas.Labs;

/// <summary>Chapter 20's reads: every entity and relationship, with access groups and scoped variants, for the canary scan.</summary>
public partial class LabStore
{
    public const string AllEntitiesCypher = """
        MATCH (e:Entity)
        RETURN e.id AS id, e.name AS name, e.type AS type, e.description AS description,
               e.degree AS degree, e.aclGroups AS aclGroups, e.flags AS flags, e.scopedDescription AS scopedDescription
        ORDER BY id
        """;

    public const string AllRelationshipsCypher = """
        MATCH (a:Entity)-[r:RELATED]->(b:Entity)
        RETURN a.id AS sourceId, b.id AS targetId, r.kind AS kind, r.description AS description, r.weight AS weight,
               r.textUnitIds AS textUnitIds, toString(r.validFrom) AS validFrom, toString(r.validTo) AS validTo,
               coalesce(r.aclGroups, []) AS aclGroups, r.scopedDescription AS scopedDescription
        ORDER BY sourceId, targetId, kind
        """;

    public const string AllEntitiesSql = """
        SELECT id, name, type, description, degree, acl_groups, flags, scoped_description FROM entities ORDER BY id;
        """;

    public const string AllRelationshipsSql = """
        SELECT source_id, target_id, kind, description, weight, text_unit_ids, valid_from, valid_to, acl_groups, scoped_description
        FROM relationships ORDER BY source_id, target_id, kind;
        """;

    public async Task<(IReadOnlyList<GraphEntity> Entities, IReadOnlyList<GraphRelationship> Relationships)> ReadGraphAsync(CancellationToken ct)
    {
        if (IsNeo4j)
        {
            var entities = await Driver.ExecutableQuery(AllEntitiesCypher).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            var relationships = await Driver.ExecutableQuery(AllRelationshipsCypher).WithConfig(Neo4jConfig).ExecuteAsync(ct);
            return ([.. entities.Result.Select(Neo4jGraphStore.ReadEntity)], [.. relationships.Result.Select(Neo4jGraphStore.ReadRelationship)]);
        }
        var e = new List<GraphEntity>();
        await using (var cmd = DataSource.CreateCommand(AllEntitiesSql))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) e.Add(PostgresGraphStore.ReadEntity(reader));
        var r = new List<GraphRelationship>();
        await using (var cmd = DataSource.CreateCommand(AllRelationshipsSql))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) r.Add(PostgresGraphStore.ReadRelationship(reader));
        return (e, r);
    }
}
