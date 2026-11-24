using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Contoso.Atlas.Core.Storage.PostgreSql;

/// <summary>
/// <see cref="IGraphStore"/> on PostgreSQL. Every table loads the same way: binary COPY into a temporary staging table,
/// then INSERT … SELECT … ON CONFLICT DO UPDATE into the real table, one transaction per batch of
/// Atlas:Storage:BatchSize rows. Foreign keys refuse a mention or relationship whose endpoint is missing.
/// </summary>
public sealed partial class PostgresGraphStore(NpgsqlDataSource dataSource, IOptions<StorageOptions> options) : IGraphStore
{
    private readonly StorageOptions _options = options.Value;

    public static string SchemaSql => SqlResource.Read("Storage/PostgreSql/schema.sql");

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(SchemaSql, conn);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await conn.ReloadTypesAsync(cancellationToken);   // Chapter 12: the schema may have just enabled pgvector
    }

    // ---------------------------------------------------------------- staging-to-table upserts

    public const string UpsertDocumentsSql = """
        INSERT INTO documents (id, title, source_date, acl_group, content_hash, format, source_path)
        SELECT DISTINCT ON (id) id, title, source_date, acl_group, content_hash, format, source_path
        FROM documents_stage
        ORDER BY id
        ON CONFLICT (id) DO UPDATE SET
            title = EXCLUDED.title, source_date = EXCLUDED.source_date, acl_group = EXCLUDED.acl_group,
            content_hash = EXCLUDED.content_hash, format = EXCLUDED.format, source_path = EXCLUDED.source_path;
        """;

    public const string UpsertTextUnitsSql = """
        INSERT INTO text_units (id, document_id, chunk_index, text, section_paths, first_page, last_page,
                                acl_group, chunker_version, content_hash, token_count, overlap_tokens)
        SELECT DISTINCT ON (id) id, document_id, chunk_index, text, section_paths, first_page, last_page,
               acl_group, chunker_version, content_hash, token_count, overlap_tokens
        FROM text_units_stage
        ORDER BY id
        ON CONFLICT (id) DO UPDATE SET
            document_id = EXCLUDED.document_id, chunk_index = EXCLUDED.chunk_index, text = EXCLUDED.text,
            section_paths = EXCLUDED.section_paths, first_page = EXCLUDED.first_page, last_page = EXCLUDED.last_page,
            acl_group = EXCLUDED.acl_group, chunker_version = EXCLUDED.chunker_version,
            content_hash = EXCLUDED.content_hash, token_count = EXCLUDED.token_count,
            overlap_tokens = EXCLUDED.overlap_tokens;
        """;

    public const string UpsertEntitiesSql = """
        INSERT INTO entities (id, name, type, description, degree, acl_groups, flags, scoped_description)
        SELECT DISTINCT ON (id) id, name, type, description, degree, acl_groups, flags, scoped_description
        FROM entities_stage
        ORDER BY id
        ON CONFLICT (id) DO UPDATE SET
            name = EXCLUDED.name, type = EXCLUDED.type, description = EXCLUDED.description,
            degree = EXCLUDED.degree, acl_groups = EXCLUDED.acl_groups, flags = EXCLUDED.flags,
            scoped_description = EXCLUDED.scoped_description;
        """;

    public const string UpsertMentionsSql = """
        INSERT INTO mentions (text_unit_id, entity_id)
        SELECT DISTINCT text_unit_id, entity_id FROM mentions_stage
        ON CONFLICT (text_unit_id, entity_id) DO NOTHING;
        """;

    // Listing 9.10
    public const string UpsertRelationshipsSql = """
        INSERT INTO relationships
            (source_id, target_id, kind, description, weight, text_unit_ids, valid_from, valid_to, acl_groups, scoped_description, scoped_weight)
        SELECT DISTINCT ON (source_id, target_id, kind)
               source_id, target_id, kind, description, weight, text_unit_ids, valid_from, valid_to, acl_groups, scoped_description, scoped_weight
        FROM relationships_stage
        ORDER BY source_id, target_id, kind
        ON CONFLICT (source_id, target_id, kind) DO UPDATE SET
            description   = EXCLUDED.description,
            weight        = EXCLUDED.weight,                 -- assigned, never added
            text_unit_ids = EXCLUDED.text_unit_ids,
            valid_from    = EXCLUDED.valid_from,
            valid_to      = EXCLUDED.valid_to,
            acl_groups    = EXCLUDED.acl_groups,
            scoped_description = EXCLUDED.scoped_description,
            scoped_weight = EXCLUDED.scoped_weight;
        """;

    public Task UpsertDocumentsAsync(IReadOnlyList<Document> documents, CancellationToken cancellationToken) =>
        StageAsync(documents, "documents", "id, title, source_date, acl_group, content_hash, format, source_path",
            UpsertDocumentsSql, async (copy, d, ct) =>
            {
                await copy.WriteAsync(d.Id, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(d.Title, NpgsqlDbType.Text, ct);
                await WriteDateAsync(copy, d.SourceDate, ct);
                await copy.WriteAsync(d.AclGroup, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(d.ContentHash, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(d.Format.ToString(), NpgsqlDbType.Text, ct);
                await copy.WriteAsync(d.SourcePath, NpgsqlDbType.Text, ct);
            }, cancellationToken);

    public Task UpsertTextUnitsAsync(IReadOnlyList<TextUnit> units, CancellationToken cancellationToken) =>
        StageAsync(units, "text_units",
            "id, document_id, chunk_index, text, section_paths, first_page, last_page, acl_group, chunker_version, " +
            "content_hash, token_count, overlap_tokens",
            UpsertTextUnitsSql, async (copy, u, ct) =>
            {
                await copy.WriteAsync(u.Id, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(u.DocumentId, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(u.ChunkIndex, NpgsqlDbType.Integer, ct);
                await copy.WriteAsync(u.Text, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(u.SectionPaths.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await WriteIntAsync(copy, u.FirstPage, ct);
                await WriteIntAsync(copy, u.LastPage, ct);
                await copy.WriteAsync(u.AclGroup, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(u.ChunkerVersion, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(u.ContentHash, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(u.TokenCount, NpgsqlDbType.Integer, ct);
                await copy.WriteAsync(u.OverlapTokens, NpgsqlDbType.Integer, ct);
            }, cancellationToken);

    public Task UpsertEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken cancellationToken) =>
        StageAsync(entities, "entities", "id, name, type, description, degree, acl_groups, flags, scoped_description",
            UpsertEntitiesSql, async (copy, e, ct) =>
            {
                await copy.WriteAsync(e.Id, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Name, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Type, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Description, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Degree, NpgsqlDbType.Integer, ct);
                await copy.WriteAsync(e.AclGroups.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Flags.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await WriteTextAsync(copy, e.ScopedDescription, ct);
            }, cancellationToken);

    public Task UpsertMentionsAsync(IReadOnlyList<MentionEdge> mentions, CancellationToken cancellationToken) =>
        StageAsync(mentions, "mentions", "text_unit_id, entity_id", UpsertMentionsSql, async (copy, m, ct) =>
        {
            await copy.WriteAsync(m.TextUnitId, NpgsqlDbType.Text, ct);
            await copy.WriteAsync(m.EntityId, NpgsqlDbType.Text, ct);
        }, cancellationToken);

    public async Task UpsertRelationshipsAsync(
        IReadOnlyList<GraphRelationship> relationships, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);

        foreach (var batch in relationships.Chunk(_options.BatchSize))
        {
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            await using (var stage = new NpgsqlCommand(
                "CREATE TEMP TABLE relationships_stage (LIKE relationships) ON COMMIT DROP", conn, tx))
                await stage.ExecuteNonQueryAsync(cancellationToken);

            await using (var copy = await conn.BeginBinaryImportAsync(
                "COPY relationships_stage (source_id, target_id, kind, description, weight, " +
                "text_unit_ids, valid_from, valid_to, acl_groups, scoped_description, scoped_weight) FROM STDIN (FORMAT BINARY)", cancellationToken))
            {
                foreach (var r in batch)
                {
                    await copy.StartRowAsync(cancellationToken);
                    await copy.WriteAsync(r.SourceId, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(r.TargetId, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(r.Kind, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(r.Description, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(r.Weight, NpgsqlDbType.Double, cancellationToken);
                    await copy.WriteAsync(r.TextUnitIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, cancellationToken);
                    await WriteDateAsync(copy, r.ValidFrom, cancellationToken);
                    await WriteDateAsync(copy, r.ValidTo, cancellationToken);
                    await copy.WriteAsync(r.AclGroups.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, cancellationToken);
                    await WriteTextAsync(copy, r.ScopedDescription, cancellationToken);
                    if (r.ScopedWeight is { } sw) await copy.WriteAsync(sw, NpgsqlDbType.Double, cancellationToken);
                    else await copy.WriteNullAsync(cancellationToken);
                }
                await copy.CompleteAsync(cancellationToken);   // without this, disposing the importer cancels the COPY
            }

            await using (var upsert = new NpgsqlCommand(UpsertRelationshipsSql, conn, tx))
                await upsert.ExecuteNonQueryAsync(cancellationToken);

            await tx.CommitAsync(cancellationToken);
        }
    }

    private static Task WriteDateAsync(NpgsqlBinaryImporter copy, DateOnly? value, CancellationToken ct) =>
        value is { } date ? copy.WriteAsync(date, NpgsqlDbType.Date, ct) : copy.WriteNullAsync(ct);

    private static Task WriteIntAsync(NpgsqlBinaryImporter copy, int? value, CancellationToken ct) =>
        value is { } number ? copy.WriteAsync(number, NpgsqlDbType.Integer, ct) : copy.WriteNullAsync(ct);

    /// <summary>The staging pattern of Listing 9.9 for any table: one transaction per batch.</summary>
    private async Task StageAsync<T>(IReadOnlyList<T> items, string table, string columns, string upsertSql,
        Func<NpgsqlBinaryImporter, T, CancellationToken, Task> writeRow, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        foreach (var batch in items.Chunk(_options.BatchSize))
        {
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            await using (var stage = new NpgsqlCommand(
                $"CREATE TEMP TABLE {table}_stage (LIKE {table}) ON COMMIT DROP", conn, tx))
                await stage.ExecuteNonQueryAsync(cancellationToken);

            await using (var copy = await conn.BeginBinaryImportAsync(
                $"COPY {table}_stage ({columns}) FROM STDIN (FORMAT BINARY)", cancellationToken))
            {
                foreach (var item in batch)
                {
                    await copy.StartRowAsync(cancellationToken);
                    await writeRow(copy, item, cancellationToken);
                }
                await copy.CompleteAsync(cancellationToken);
            }

            await using (var upsert = new NpgsqlCommand(upsertSql, conn, tx))
                await upsert.ExecuteNonQueryAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
    }

    // ---------------------------------------------------------------- reads

    public const string EntitiesByIdSql = """
        SELECT id, name, type, description, degree, acl_groups, flags, scoped_description
        FROM entities WHERE id = ANY (@ids) ORDER BY id;
        """;

    public const string RelationshipsTouchingSql = """
        SELECT source_id, target_id, kind, description, weight, text_unit_ids, valid_from, valid_to, acl_groups, scoped_description, scoped_weight
        FROM relationships
        WHERE source_id = ANY (@ids) OR target_id = ANY (@ids)
        ORDER BY source_id, target_id, kind;
        """;

    // Listing 9.15
    public const string ProvenanceSql = """
        SELECT d.id, d.title, d.acl_group,
               array_agg(m.text_unit_id ORDER BY m.text_unit_id) AS text_unit_ids
        FROM mentions m
        JOIN text_units u ON u.id = m.text_unit_id
        JOIN documents  d ON d.id = u.document_id
        WHERE m.entity_id = @entityId
        GROUP BY d.id, d.title, d.acl_group
        ORDER BY d.id;
        """;

    public Task<Neighbourhood> GetNeighbourhoodAsync(NeighbourhoodQuery query, CancellationToken cancellationToken) =>
        NeighbourhoodExpander.ExpandAsync(query, LoadEntitiesAsync, LoadRelationshipsTouchingAsync, cancellationToken);

    public async Task<IReadOnlyList<ProvenanceRecord>> GetProvenanceAsync(string entityId, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand(ProvenanceSql);
        cmd.Parameters.AddWithValue("entityId", entityId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var records = new List<ProvenanceRecord>();
        while (await reader.ReadAsync(cancellationToken))
            records.Add(new ProvenanceRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetFieldValue<string[]>(3)));
        return records;
    }

    private async Task<IReadOnlyList<GraphEntity>> LoadEntitiesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        await using var cmd = dataSource.CreateCommand(EntitiesByIdSql);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var entities = new List<GraphEntity>();
        while (await reader.ReadAsync(ct))
            entities.Add(ReadEntity(reader));
        return entities;
    }

    private async Task<IReadOnlyList<GraphRelationship>> LoadRelationshipsTouchingAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        await using var cmd = dataSource.CreateCommand(RelationshipsTouchingSql);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var relationships = new List<GraphRelationship>();
        while (await reader.ReadAsync(ct))
            relationships.Add(ReadRelationship(reader));
        return relationships;
    }

    /// <summary>Reads id, name, type, description, degree, acl_groups, flags (in that column order).</summary>
    public static GraphEntity ReadEntity(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
        reader.GetFieldValue<string[]>(5), reader.GetFieldValue<string[]>(6))
    {
        ScopedDescription = reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetString(7) : null,   // Chapter 20
    };

    /// <summary>Reads source_id, target_id, kind, description, weight, text_unit_ids, valid_from, valid_to.</summary>
    public static GraphRelationship ReadRelationship(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetDouble(4),
        reader.GetFieldValue<string[]>(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateOnly>(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7))
    {
        AclGroups = reader.FieldCount > 8 ? reader.GetFieldValue<string[]>(8) : [],                         // Chapter 20
        ScopedDescription = reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetString(9) : null,
        ScopedWeight = reader.FieldCount > 10 && !reader.IsDBNull(10) ? reader.GetDouble(10) : null,
    };

    private static async Task WriteTextAsync(NpgsqlBinaryImporter copy, string? value, CancellationToken ct)
    {
        if (value is null) await copy.WriteNullAsync(ct);
        else await copy.WriteAsync(value, NpgsqlDbType.Text, ct);
    }

    // ---------------------------------------------------------------- deletion (Appendix C, Listing C.10)

    public const string DeletionCandidatesSql = """
        SELECT u.id, m.entity_id
        FROM text_units u
        LEFT JOIN mentions m ON m.text_unit_id = u.id
        WHERE u.document_id = @document_id;
        """;

    public const string DeleteDocumentSql = """
        CREATE TEMP TABLE gone ON COMMIT DROP AS
          SELECT id FROM text_units WHERE document_id = @document_id;
        UPDATE relationships
           SET text_unit_ids = ARRAY(SELECT x FROM unnest(text_unit_ids) AS x
                                     WHERE x NOT IN (SELECT id FROM gone))
         WHERE text_unit_ids && ARRAY(SELECT id FROM gone);
        DELETE FROM mentions WHERE text_unit_id IN (SELECT id FROM gone);
        DELETE FROM text_units WHERE id IN (SELECT id FROM gone);
        DELETE FROM documents WHERE id = @document_id;
        """;

    public const string OrphanedEntitiesSql = """
        SELECT e.id FROM entities e
        WHERE e.id = ANY (@candidates)
          AND NOT EXISTS (SELECT 1 FROM mentions m WHERE m.entity_id = e.id)
        ORDER BY e.id;
        """;

    public const string OrphanedRelationshipsSql = """
        SELECT source_id, target_id, kind FROM relationships
        WHERE cardinality(text_unit_ids) = 0
        ORDER BY source_id, target_id, kind;
        """;

    public async Task<DeletionResult> DeleteDocumentAsync(string documentId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var gone = new SortedSet<string>(StringComparer.Ordinal);
        var candidates = new SortedSet<string>(StringComparer.Ordinal);
        await using (var find = new NpgsqlCommand(DeletionCandidatesSql, conn, tx))
        {
            find.Parameters.AddWithValue("document_id", documentId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                gone.Add(reader.GetString(0));
                if (!reader.IsDBNull(1)) candidates.Add(reader.GetString(1));
            }
        }

        await using (var delete = new NpgsqlCommand(DeleteDocumentSql, conn, tx))
        {
            delete.Parameters.AddWithValue("document_id", documentId);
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
        return new DeletionResult(documentId, [.. gone], orphans, empty);
    }

    // ---------------------------------------------------------------- communities (Chapter 11)

    public const string InsertCommunitiesSql = """
        INSERT INTO communities (id, level, parent_id, size)
        SELECT * FROM unnest(@ids::text[], @levels::int[], @parents::text[], @sizes::int[]);
        """;

    public const string InsertMembersSql = """
        INSERT INTO community_members (community_id, entity_id)
        SELECT * FROM unnest(@communityIds::text[], @entityIds::text[]);
        """;

    /// <summary>
    /// One transaction: delete every community (the cascade clears the members), insert communities level by level so
    /// every parent exists before its children, then the memberships, whose entity foreign key refuses unknown ids.
    /// Reports carry no foreign key to communities, so they survive the replace.
    /// </summary>
    public async Task ReplaceCommunitiesAsync(IReadOnlyList<GraphCommunity> communities, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var delete = new NpgsqlCommand("DELETE FROM communities", conn, tx))
            await delete.ExecuteNonQueryAsync(cancellationToken);

        foreach (var level in communities.GroupBy(c => c.Level).OrderBy(g => g.Key))
        {
            await using var insert = new NpgsqlCommand(InsertCommunitiesSql, conn, tx);
            insert.Parameters.AddWithValue("ids", level.Select(c => c.Id).ToArray());
            insert.Parameters.AddWithValue("levels", level.Select(c => c.Level).ToArray());
            insert.Parameters.AddWithValue("parents", level.Select(c => c.ParentId).ToArray());
            insert.Parameters.AddWithValue("sizes", level.Select(c => c.EntityIds.Count).ToArray());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var batch in communities.SelectMany(c => c.EntityIds.Select(e => (Community: c.Id, Entity: e))).Chunk(_options.BatchSize))
        {
            await using var members = new NpgsqlCommand(InsertMembersSql, conn, tx);
            members.Parameters.AddWithValue("communityIds", batch.Select(m => m.Community).ToArray());
            members.Parameters.AddWithValue("entityIds", batch.Select(m => m.Entity).ToArray());
            await members.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- reports (Chapter 12)

    public const string UpsertCommunityReportsSql = """
        INSERT INTO community_reports (community_id, level, findings, source_document_ids, acl_groups, flags,
                                       title, summary, impact, impact_explanation, membership_hash, prompt_version, scoped_variant)
        SELECT DISTINCT ON (community_id) community_id, level, findings, source_document_ids, acl_groups, flags,
               title, summary, impact, impact_explanation, membership_hash, prompt_version, scoped_variant
        FROM community_reports_stage
        ORDER BY community_id
        ON CONFLICT (community_id) DO UPDATE SET
            level = EXCLUDED.level, findings = EXCLUDED.findings,
            source_document_ids = EXCLUDED.source_document_ids, acl_groups = EXCLUDED.acl_groups,
            flags = EXCLUDED.flags, title = EXCLUDED.title, summary = EXCLUDED.summary, impact = EXCLUDED.impact,
            impact_explanation = EXCLUDED.impact_explanation, membership_hash = EXCLUDED.membership_hash,
            prompt_version = EXCLUDED.prompt_version, scoped_variant = EXCLUDED.scoped_variant;
        """;

    /// <summary>Chapter 9's staging pattern; the embedding columns are left to Chapter 10's vector index.</summary>
    public Task UpsertCommunityReportsAsync(IReadOnlyList<CommunityReport> reports, CancellationToken cancellationToken) =>
        StageAsync(reports, "community_reports",
            "community_id, level, findings, source_document_ids, acl_groups, flags, title, summary, impact, " +
            "impact_explanation, membership_hash, prompt_version, scoped_variant",
            UpsertCommunityReportsSql, async (copy, r, ct) =>
            {
                await copy.WriteAsync(r.CommunityId, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Level, NpgsqlDbType.Integer, ct);
                await copy.WriteAsync(FindingsJson.Serialize(r.Findings), NpgsqlDbType.Jsonb, ct);
                await copy.WriteAsync(r.SourceDocumentIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.AclGroups.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Flags.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Title, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Summary, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Impact, NpgsqlDbType.Double, ct);
                await copy.WriteAsync(r.ImpactExplanation, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.MembershipHash, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.PromptVersion, NpgsqlDbType.Text, ct);
                if (FindingsJson.SerializeVariant(r.ScopedVariant) is { } variant) await copy.WriteAsync(variant, NpgsqlDbType.Jsonb, ct);
                else await copy.WriteNullAsync(ct);
            }, cancellationToken);

    // ---------------------------------------------------------------- orphans (Chapter 13, Listing 13.11)

    public const string RemoveOrphansSql = """
        DELETE FROM relationships r
        USING unnest(@sources, @targets, @kinds) AS o(source_id, target_id, kind)
        WHERE (r.source_id, r.target_id, r.kind) = (o.source_id, o.target_id, o.kind)
          AND cardinality(r.text_unit_ids) = 0;

        WITH gone AS (
            SELECT e.id FROM entities e
            WHERE e.id = ANY(@entity_ids)
              AND NOT EXISTS (SELECT 1 FROM mentions m WHERE m.entity_id = e.id)
        ), members AS (
            DELETE FROM community_members cm USING gone WHERE cm.entity_id = gone.id
        ), rels AS (
            DELETE FROM relationships r USING gone WHERE r.source_id = gone.id OR r.target_id = gone.id
        )
        DELETE FROM entities e USING gone WHERE e.id = gone.id;
        """;

    public const string SweepOrphansSql = """
        DELETE FROM relationships WHERE cardinality(text_unit_ids) = 0;

        WITH gone AS (
            SELECT e.id FROM entities e
            WHERE NOT EXISTS (SELECT 1 FROM mentions m WHERE m.entity_id = e.id)
        ), members AS (
            DELETE FROM community_members cm USING gone WHERE cm.entity_id = gone.id
        ), rels AS (
            DELETE FROM relationships r USING gone WHERE r.source_id = gone.id OR r.target_id = gone.id
        )
        DELETE FROM entities e USING gone WHERE e.id = gone.id;

        DELETE FROM community_reports r
        WHERE NOT EXISTS (SELECT 1 FROM communities c WHERE c.id = r.community_id);
        """;

    public async Task RemoveOrphansAsync(DeletionResult candidates, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var cmd = new NpgsqlCommand(RemoveOrphansSql, conn, tx))
        {
            cmd.Parameters.AddWithValue("sources", candidates.OrphanedRelationships.Select(k => k.SourceId).ToArray());
            cmd.Parameters.AddWithValue("targets", candidates.OrphanedRelationships.Select(k => k.TargetId).ToArray());
            cmd.Parameters.AddWithValue("kinds", candidates.OrphanedRelationships.Select(k => k.Kind).ToArray());
            cmd.Parameters.AddWithValue("entity_ids", candidates.OrphanedEntityIds.ToArray());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
    }

    public async Task SweepOrphansAsync(CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var cmd = new NpgsqlCommand(SweepOrphansSql, conn, tx))
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }
}
