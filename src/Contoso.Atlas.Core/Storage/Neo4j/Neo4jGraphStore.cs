using System.Globalization;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace Contoso.Atlas.Core.Storage.Neo4j;

/// <summary>
/// <see cref="IGraphStore"/> on Neo4j 5.26 LTS. Every write is an UNWIND batch in a managed transaction whose lambda only
/// runs the statement and returns a count; the count is checked after the commit. Every value is a parameter.
/// </summary>
public sealed partial class Neo4jGraphStore(IDriver driver, IOptions<StorageOptions> options) : IGraphStore
{
    private readonly StorageOptions _options = options.Value;

    // ---------------------------------------------------------------- schema (Listing 9.4)

    private static readonly string[] SchemaStatements =
    [
        "CREATE CONSTRAINT document_id IF NOT EXISTS FOR (d:Document) REQUIRE d.id IS UNIQUE",
        "CREATE CONSTRAINT text_unit_id IF NOT EXISTS FOR (u:TextUnit) REQUIRE u.id IS UNIQUE",
        "CREATE CONSTRAINT entity_id IF NOT EXISTS FOR (e:Entity) REQUIRE e.id IS UNIQUE",
        "CREATE INDEX entity_type IF NOT EXISTS FOR (e:Entity) ON (e.type)",
        "CREATE CONSTRAINT community_id IF NOT EXISTS FOR (c:Community) REQUIRE c.id IS UNIQUE",   // Chapter 11
        "CREATE CONSTRAINT community_report_id IF NOT EXISTS FOR (r:CommunityReport) REQUIRE r.id IS UNIQUE",   // Chapter 12
        FullTextIndexCypher,                                                                                   // Chapter 17
    ];

    /// <summary>The schema statements, in the order EnsureSchemaAsync runs them.</summary>
    public static IReadOnlyList<string> Schema => SchemaStatements;

    /// <summary>The names of the uniqueness constraints the schema creates (the Chapter 9 lab's trap drops them).</summary>
    public static IReadOnlyList<string> ConstraintNames =>
        [.. SchemaStatements.Where(s => s.StartsWith("CREATE CONSTRAINT ", StringComparison.Ordinal))
            .Select(s => s.Split(' ')[2])];

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        await driver.VerifyConnectivityAsync();
        foreach (var statement in SchemaStatements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await driver.ExecutableQuery(statement)
                .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
                .ExecuteAsync();
        }
    }

    // ---------------------------------------------------------------- upserts (Listing 9.5 and the node statements)

    public const string UpsertDocumentsCypher = """
        UNWIND $rows AS row
        MERGE (d:Document {id: row.id})
        SET d.title = row.title, d.sourceDate = date(row.sourceDate), d.aclGroup = row.aclGroup,
            d.contentHash = row.contentHash, d.format = row.format, d.sourcePath = row.sourcePath
        RETURN count(d) AS written
        """;

    // The document must already exist: MATCH, never MERGE, so a unit can't create a bare document.
    public const string UpsertTextUnitsCypher = """
        UNWIND $rows AS row
        MATCH (d:Document {id: row.documentId})
        MERGE (u:TextUnit {id: row.id})
        SET u.documentId = row.documentId, u.chunkIndex = row.chunkIndex, u.text = row.text,
            u.sectionPaths = row.sectionPaths, u.firstPage = row.firstPage, u.lastPage = row.lastPage,
            u.aclGroup = row.aclGroup, u.chunkerVersion = row.chunkerVersion, u.contentHash = row.contentHash,
            u.tokenCount = row.tokenCount, u.overlapTokens = row.overlapTokens
        MERGE (d)-[:HAS_CHUNK]->(u)
        RETURN count(u) AS written
        """;

    public const string UpsertEntitiesCypher = """
        UNWIND $rows AS row
        MERGE (e:Entity {id: row.id})
        SET e.name = row.name, e.type = row.type, e.description = row.description,
            e.degree = row.degree, e.aclGroups = row.aclGroups, e.flags = row.flags,
            e.scopedDescription = row.scopedDescription
        RETURN count(e) AS written
        """;

    public const string UpsertMentionsCypher = """
        UNWIND $rows AS row
        MATCH (u:TextUnit {id: row.textUnitId})
        MATCH (e:Entity {id: row.entityId})
        MERGE (u)-[m:MENTIONS]->(e)
        RETURN count(m) AS written
        """;

    // Endpoints must already exist: they are matched, never merged, and the weight is assigned, never added.
    public const string UpsertRelationshipsCypher = """
        UNWIND $rows AS row
        MATCH (a:Entity {id: row.sourceId})
        MATCH (b:Entity {id: row.targetId})
        MERGE (a)-[r:RELATED {kind: row.kind}]->(b)
        SET r.description = row.description, r.weight = row.weight,
            r.textUnitIds = row.textUnitIds, r.aclGroups = row.aclGroups, r.scopedDescription = row.scopedDescription,
            r.scopedWeight = row.scopedWeight,
            r.validFrom = date(row.validFrom), r.validTo = date(row.validTo)
        RETURN count(r) AS written
        """;

    public Task UpsertDocumentsAsync(IReadOnlyList<Document> documents, CancellationToken cancellationToken) =>
        WriteBatchesAsync(documents, UpsertDocumentsCypher, "Document", d => new Dictionary<string, object?>
        {
            ["id"] = d.Id, ["title"] = d.Title,
            ["sourceDate"] = d.SourceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["aclGroup"] = d.AclGroup, ["contentHash"] = d.ContentHash, ["format"] = d.Format.ToString(),
            ["sourcePath"] = d.SourcePath,
        }, cancellationToken);

    public Task UpsertTextUnitsAsync(IReadOnlyList<TextUnit> units, CancellationToken cancellationToken) =>
        WriteBatchesAsync(units, UpsertTextUnitsCypher, "TextUnit (is its document loaded?)", u => new Dictionary<string, object?>
        {
            ["id"] = u.Id, ["documentId"] = u.DocumentId, ["chunkIndex"] = u.ChunkIndex, ["text"] = u.Text,
            ["sectionPaths"] = u.SectionPaths.ToArray(), ["firstPage"] = u.FirstPage, ["lastPage"] = u.LastPage,
            ["aclGroup"] = u.AclGroup, ["chunkerVersion"] = u.ChunkerVersion, ["contentHash"] = u.ContentHash,
            ["tokenCount"] = u.TokenCount, ["overlapTokens"] = u.OverlapTokens,
        }, cancellationToken);

    public Task UpsertEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken cancellationToken) =>
        WriteBatchesAsync(entities, UpsertEntitiesCypher, "Entity", e => new Dictionary<string, object?>
        {
            ["id"] = e.Id, ["name"] = e.Name, ["type"] = e.Type, ["description"] = e.Description,
            ["degree"] = e.Degree, ["aclGroups"] = e.AclGroups.ToArray(), ["flags"] = e.Flags.ToArray(),
            ["scopedDescription"] = e.ScopedDescription,
        }, cancellationToken);

    public Task UpsertMentionsAsync(IReadOnlyList<MentionEdge> mentions, CancellationToken cancellationToken) =>
        WriteBatchesAsync(mentions, UpsertMentionsCypher, "MENTIONS (is the unit or the entity missing?)",
            m => new Dictionary<string, object?> { ["textUnitId"] = m.TextUnitId, ["entityId"] = m.EntityId },
            cancellationToken);

    public async Task UpsertRelationshipsAsync(
        IReadOnlyList<GraphRelationship> relationships, CancellationToken cancellationToken)
    {
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));

        foreach (var batch in relationships.Chunk(_options.BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = batch.Select(r => new Dictionary<string, object?>
            {
                ["sourceId"] = r.SourceId, ["targetId"] = r.TargetId, ["kind"] = r.Kind,
                ["description"] = r.Description, ["weight"] = r.Weight,
                ["textUnitIds"] = r.TextUnitIds.ToArray(),
                ["aclGroups"] = r.AclGroups.ToArray(), ["scopedDescription"] = r.ScopedDescription, ["scopedWeight"] = r.ScopedWeight,
                ["validFrom"] = r.ValidFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["validTo"] = r.ValidTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }).ToList();

            // A transient failure re-runs this lambda: no counters, logs or model calls inside.
            long written = await session.ExecuteWriteAsync(async tx =>
            {
                IResultCursor cursor = await tx.RunAsync(UpsertRelationshipsCypher, new { rows });
                IRecord record = await cursor.SingleAsync();
                return record["written"].As<long>();
            });

            if (written != rows.Count)
                throw new InvalidOperationException(
                    $"Relationship batch wrote {written} of {rows.Count} rows; an endpoint entity is missing.");
        }
    }

    /// <summary>The node and mention batches: the same shape as Listing 9.6, one managed transaction per batch.</summary>
    private async Task WriteBatchesAsync<T>(IReadOnlyList<T> items, string cypher, string what,
        Func<T, Dictionary<string, object?>> toRow, CancellationToken cancellationToken)
    {
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        foreach (var batch in items.Chunk(_options.BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = batch.Select(toRow).ToList();
            long written = await session.ExecuteWriteAsync(async tx =>
            {
                IResultCursor cursor = await tx.RunAsync(cypher, new { rows });
                IRecord record = await cursor.SingleAsync();
                return record["written"].As<long>();
            });
            if (written != rows.Count)
                throw new InvalidOperationException($"{what} batch wrote {written} of {rows.Count} rows.");
        }
    }

    // ---------------------------------------------------------------- reads

    public const string EntitiesByIdCypher = """
        UNWIND $ids AS id
        MATCH (e:Entity {id: id})
        RETURN e.id AS id, e.name AS name, e.type AS type, e.description AS description,
               e.degree AS degree, e.aclGroups AS aclGroups, e.flags AS flags, e.scopedDescription AS scopedDescription
        """;

    public const string RelationshipsTouchingCypher = """
        UNWIND $ids AS id
        MATCH (:Entity {id: id})-[r:RELATED]-(:Entity)
        WITH DISTINCT r
        RETURN startNode(r).id AS sourceId, endNode(r).id AS targetId, r.kind AS kind,
               r.description AS description, r.weight AS weight, r.textUnitIds AS textUnitIds,
               toString(r.validFrom) AS validFrom, toString(r.validTo) AS validTo,
               coalesce(r.aclGroups, []) AS aclGroups, r.scopedDescription AS scopedDescription, r.scopedWeight AS scopedWeight
        """;

    // Listing 9.14
    public const string ProvenanceCypher = """
        MATCH (e:Entity {id: $entityId})<-[:MENTIONS]-(u:TextUnit)<-[:HAS_CHUNK]-(d:Document)
        RETURN d.id AS documentId, d.title AS title, d.aclGroup AS aclGroup,
               collect(u.id) AS textUnitIds
        ORDER BY documentId
        """;

    public Task<Neighbourhood> GetNeighbourhoodAsync(NeighbourhoodQuery query, CancellationToken cancellationToken) =>
        NeighbourhoodExpander.ExpandAsync(query, LoadEntitiesAsync, LoadRelationshipsTouchingAsync, cancellationToken);

    public async Task<IReadOnlyList<ProvenanceRecord>> GetProvenanceAsync(string entityId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        return await session.ExecuteReadAsync(async tx =>
        {
            IResultCursor cursor = await tx.RunAsync(ProvenanceCypher, new { entityId });
            return await cursor.ToListAsync(r => new ProvenanceRecord(
                r["documentId"].As<string>(), r["title"].As<string>(), r["aclGroup"].As<string>(),
                r["textUnitIds"].As<List<string>>()));
        });
    }

    private async Task<IReadOnlyList<GraphEntity>> LoadEntitiesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        ct.ThrowIfCancellationRequested();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        return await session.ExecuteReadAsync(async tx =>
        {
            IResultCursor cursor = await tx.RunAsync(EntitiesByIdCypher, new { ids = ids.ToArray() });
            return await cursor.ToListAsync(ReadEntity);
        });
    }

    private async Task<IReadOnlyList<GraphRelationship>> LoadRelationshipsTouchingAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        ct.ThrowIfCancellationRequested();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        return await session.ExecuteReadAsync(async tx =>
        {
            IResultCursor cursor = await tx.RunAsync(RelationshipsTouchingCypher, new { ids = ids.ToArray() });
            return await cursor.ToListAsync(ReadRelationship);
        });
    }

    /// <summary>Reads an entity from a record with Listing 9.5's property names as columns.</summary>
    public static GraphEntity ReadEntity(IRecord r) => new(
        r["id"].As<string>(), r["name"].As<string>(), r["type"].As<string>(), r["description"].As<string>(),
        r["degree"].As<int>(), r["aclGroups"].As<List<string>>(), r["flags"].As<List<string>>())
    {
        ScopedDescription = r.Keys.Contains("scopedDescription") ? r["scopedDescription"] as string : null,
    };

    /// <summary>Reads a relationship whose dates were returned with toString(date).</summary>
    public static GraphRelationship ReadRelationship(IRecord r) => new(
        r["sourceId"].As<string>(), r["targetId"].As<string>(), r["kind"].As<string>(), r["description"].As<string>(),
        r["weight"].As<double>(), r["textUnitIds"].As<List<string>>(),
        ParseDate(r["validFrom"].As<string?>()), ParseDate(r["validTo"].As<string?>()))
    {
        AclGroups = Strings(r, "aclGroups"),
        ScopedDescription = r.Keys.Contains("scopedDescription") ? r["scopedDescription"] as string : null,
        ScopedWeight = r.Keys.Contains("scopedWeight") && r["scopedWeight"] is double w ? w : null,
    };

    /// <summary>A list property that older nodes and edges may lack (read as empty).</summary>
    public static IReadOnlyList<string> Strings(IRecord r, string key) =>
        r.Keys.Contains(key) && r[key] is IEnumerable<object> values ? [.. values.Select(v => v.ToString()!)] : [];

    public static DateOnly? ParseDate(string? value) =>
        value is null ? null : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- deletion (Appendix C, Listing C.9)

    public const string DeletionCandidatesCypher = """
        MATCH (:Document {id: $documentId})-[:HAS_CHUNK]->(u:TextUnit)
        OPTIONAL MATCH (u)-[:MENTIONS]->(e:Entity)
        RETURN collect(DISTINCT u.id) AS gone, collect(DISTINCT e.id) AS candidates
        """;

    public const string StripTextUnitIdsCypher = """
        MATCH (:Document {id: $documentId})-[:HAS_CHUNK]->(u:TextUnit)
        WITH collect(u.id) AS gone
        MATCH ()-[r:RELATED]->()
        WHERE any(id IN r.textUnitIds WHERE id IN gone)
        SET r.textUnitIds = [id IN r.textUnitIds WHERE NOT id IN gone]
        """;

    public const string DeleteDocumentCypher = """
        MATCH (d:Document {id: $documentId})
        OPTIONAL MATCH (d)-[:HAS_CHUNK]->(u:TextUnit)
        DETACH DELETE u, d
        """;

    public const string OrphanedEntitiesCypher = """
        UNWIND $candidates AS id
        MATCH (e:Entity {id: id})
        WHERE NOT (e)<-[:MENTIONS]-(:TextUnit)
        RETURN e.id AS id
        ORDER BY id
        """;

    public const string OrphanedRelationshipsCypher = """
        MATCH (a:Entity)-[r:RELATED]->(b:Entity)
        WHERE size(r.textUnitIds) = 0
        RETURN a.id AS sourceId, b.id AS targetId, r.kind AS kind
        ORDER BY sourceId, targetId, kind
        """;

    public async Task<DeletionResult> DeleteDocumentAsync(string documentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        // One transaction; the lambda only runs statements, so a retry repeats nothing outside it.
        return await session.ExecuteWriteAsync(async tx =>
        {
            var found = await (await tx.RunAsync(DeletionCandidatesCypher, new { documentId })).SingleAsync();
            var gone = found["gone"].As<List<string>>();
            var candidates = found["candidates"].As<List<string>>();
            await (await tx.RunAsync(StripTextUnitIdsCypher, new { documentId })).ConsumeAsync();
            await (await tx.RunAsync(DeleteDocumentCypher, new { documentId })).ConsumeAsync();
            var orphans = await (await tx.RunAsync(OrphanedEntitiesCypher, new { candidates })).ToListAsync(r => r["id"].As<string>());
            var empty = await (await tx.RunAsync(OrphanedRelationshipsCypher)).ToListAsync(r =>
                new RelationshipKey(r["sourceId"].As<string>(), r["targetId"].As<string>(), r["kind"].As<string>()));
            return new DeletionResult(documentId, [.. gone.Order(StringComparer.Ordinal)], orphans, empty);
        });
    }

    // ---------------------------------------------------------------- communities (Chapter 11, Listing 11.9)

    public const string DeleteCommunitiesCypher = "MATCH (c:Community) DETACH DELETE c";

    public const string WriteCommunitiesCypher = """
        UNWIND $communities AS c
        MERGE (n:Community {id: c.id})
        SET n.level = c.level, n.size = size(c.entityIds)
        WITH n, c
        UNWIND c.entityIds AS entityId
        MATCH (e:Entity {id: entityId})
        MERGE (e)-[:IN_COMMUNITY]->(n)
        RETURN count(*) AS memberships
        """;

    public const string WriteParentLinksCypher = """
        UNWIND $communities AS c
        WITH c WHERE c.parentId IS NOT NULL
        MATCH (p:Community {id: c.parentId}), (child:Community {id: c.id})
        MERGE (p)-[:PARENT_OF]->(child)
        """;

    public async Task ReplaceCommunitiesAsync(IReadOnlyList<GraphCommunity> communities, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = communities.Select(c => new Dictionary<string, object?>
        {
            ["id"] = c.Id, ["level"] = c.Level, ["parentId"] = c.ParentId, ["entityIds"] = c.EntityIds.ToArray(),
        }).ToList();
        long sent = communities.Sum(c => c.EntityIds.Count);

        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        // One transaction whose lambda only runs statements, so a retry is safe. Deleting the communities also
        // detaches their HAS_REPORT edges; the report nodes stay (Chapter 13 decides which to keep).
        long memberships = await session.ExecuteWriteAsync(async tx =>
        {
            await (await tx.RunAsync(DeleteCommunitiesCypher)).ConsumeAsync();
            long written = rows.Count == 0 ? 0
                : (await (await tx.RunAsync(WriteCommunitiesCypher, new { communities = rows })).SingleAsync())["memberships"].As<long>();
            await (await tx.RunAsync(WriteParentLinksCypher, new { communities = rows })).ConsumeAsync();
            return written;
        });

        if (memberships != sent)
            throw new InvalidOperationException(
                $"Community write recorded {memberships} of {sent} memberships; an entity id is missing.");
    }

    // ---------------------------------------------------------------- reports (Chapter 12, Listing 12.6)

    public const string UpsertCommunityReportsCypher = """
        UNWIND $rows AS row
        MATCH (c:Community {id: row.communityId})
        MERGE (r:CommunityReport {id: row.communityId})
        SET r.level = row.level, r.title = row.title, r.findings = row.findingsJson,
            r.summary = row.summary, r.impact = row.impact, r.impactExplanation = row.impactExplanation,
            r.sourceDocumentIds = row.sourceDocumentIds, r.aclGroups = row.aclGroups, r.flags = row.flags,
            r.membershipHash = row.membershipHash, r.promptVersion = row.promptVersion,
            r.scopedVariant = row.scopedVariantJson
        MERGE (c)-[:HAS_REPORT]->(r)
        RETURN count(r) AS written
        """;

    public Task UpsertCommunityReportsAsync(IReadOnlyList<CommunityReport> reports, CancellationToken cancellationToken) =>
        WriteBatchesAsync(reports, UpsertCommunityReportsCypher, "CommunityReport (is its community stored?)", r => new Dictionary<string, object?>
        {
            ["communityId"] = r.CommunityId, ["level"] = r.Level, ["title"] = r.Title, ["summary"] = r.Summary,
            ["impact"] = r.Impact, ["impactExplanation"] = r.ImpactExplanation,
            ["findingsJson"] = FindingsJson.Serialize(r.Findings),
            ["sourceDocumentIds"] = r.SourceDocumentIds.ToArray(), ["aclGroups"] = r.AclGroups.ToArray(),
            ["flags"] = r.Flags.ToArray(), ["membershipHash"] = r.MembershipHash, ["promptVersion"] = r.PromptVersion,
            ["scopedVariantJson"] = FindingsJson.SerializeVariant(r.ScopedVariant),
        }, cancellationToken);

    // ---------------------------------------------------------------- orphans (Chapter 13, Listing 13.10)

    public const string RemoveOrphanRelationshipsCypher = """
        UNWIND $relationships AS row
        MATCH (:Entity {id: row.source})-[r:RELATED {kind: row.kind}]->(:Entity {id: row.target})
        WHERE size(r.textUnitIds) = 0
        DELETE r
        """;

    // second statement, run with tx.RunAsync in the same managed transaction
    public const string RemoveOrphanEntitiesCypher = """
        UNWIND $entityIds AS id
        MATCH (e:Entity {id: id})
        WHERE NOT EXISTS { MATCH (:TextUnit)-[:MENTIONS]->(e) }
        DETACH DELETE e;
        """;

    public const string SweepRelationshipsCypher = """
        MATCH (:Entity)-[r:RELATED]->(:Entity)
        WHERE size(r.textUnitIds) = 0
        DELETE r
        """;

    public const string SweepEntitiesCypher = """
        MATCH (e:Entity)
        WHERE NOT EXISTS { MATCH (:TextUnit)-[:MENTIONS]->(e) }
        DETACH DELETE e
        """;

    // A report no community points at was retired by the last re-cluster (its vector is a property, so it goes too).
    public const string SweepReportsCypher = """
        MATCH (r:CommunityReport)
        WHERE NOT EXISTS { MATCH (:Community)-[:HAS_REPORT]->(r) }
        DETACH DELETE r
        """;

    public async Task RemoveOrphansAsync(DeletionResult candidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var relationships = candidates.OrphanedRelationships.Select(k => new Dictionary<string, object?>
        {
            ["source"] = k.SourceId, ["target"] = k.TargetId, ["kind"] = k.Kind,
        }).ToList();
        var entityIds = candidates.OrphanedEntityIds.ToArray();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        await session.ExecuteWriteAsync(async tx =>
        {
            await (await tx.RunAsync(RemoveOrphanRelationshipsCypher, new { relationships })).ConsumeAsync();
            await (await tx.RunAsync(RemoveOrphanEntitiesCypher, new { entityIds })).ConsumeAsync();
        });
    }

    public async Task SweepOrphansAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = driver.AsyncSession(o => o.WithDatabase(_options.Neo4j.Database));
        await session.ExecuteWriteAsync(async tx =>
        {
            await (await tx.RunAsync(SweepRelationshipsCypher)).ConsumeAsync();
            await (await tx.RunAsync(SweepEntitiesCypher)).ConsumeAsync();
            await (await tx.RunAsync(SweepReportsCypher)).ConsumeAsync();
        });
    }
}
