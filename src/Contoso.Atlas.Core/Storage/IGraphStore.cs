using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Local;

namespace Contoso.Atlas.Core.Storage;

public sealed record GraphEntity(
    string Id, string Name, string Type, string Description, int Degree,
    IReadOnlyList<string> AclGroups, IReadOnlyList<string> Flags)
{
    /// <summary>Chapter 20: a mixed entity's second description, summarized from its eng-all mentions only; null otherwise.</summary>
    public string? ScopedDescription { get; init; }
}

public sealed record GraphRelationship(
    string SourceId, string TargetId,
    string Kind,                       // "" for extracted links; OWNS, LEADS, MEMBER_OF when dated
    string Description, double Weight,
    IReadOnlyList<string> TextUnitIds,
    DateOnly? ValidFrom, DateOnly? ValidTo)
{
    /// <summary>The union of its text units' access groups (Chapter 8 computes it; both stores keep it from Chapter 20).</summary>
    public IReadOnlyList<string> AclGroups { get; init; } = [];

    /// <summary>Chapter 20: a mixed relationship's description from its eng-all provenance; null otherwise.</summary>
    public string? ScopedDescription { get; init; }

    /// <summary>Chapter 20: its weight from eng-all mentions only (the aggregator's sum, no model call); null otherwise.</summary>
    public double? ScopedWeight { get; init; }
}
    // Chapter 8's observed range and inferred flag stay in the resolution output: the store keeps the stated interval.

public sealed record MentionEdge(string TextUnitId, string EntityId);

public sealed record NeighbourhoodQuery(
    IReadOnlyList<string> SeedIds, int MaxHops,
    IReadOnlySet<string> EntityTypes, int MaxRelationshipsPerEntity);   // an empty type set admits every type

/// <summary>The seeds, every entity the expansion reached, and the relationships it walked.</summary>
public sealed record Neighbourhood(IReadOnlyList<GraphEntity> Entities, IReadOnlyList<GraphRelationship> Relationships);

/// <summary>One document behind an entity, reached through MENTIONS and HAS_CHUNK (Listings 9.14 and 9.15).</summary>
public sealed record ProvenanceRecord(string DocumentId, string Title, string AclGroup, IReadOnlyList<string> TextUnitIds);

/// <summary>A RELATED edge's stored key: source, target and kind.</summary>
public sealed record RelationshipKey(string SourceId, string TargetId, string Kind)
{
    /// <summary>"{SourceId}|{TargetId}|{Kind}", the form Chapter 12's findings store.</summary>
    public override string ToString() => $"{SourceId}|{TargetId}|{Kind}";

    public static RelationshipKey Of(GraphRelationship r) => new(r.SourceId, r.TargetId, r.Kind);

    public static RelationshipKey Parse(string key)
    {
        var parts = key.Split('|');
        return parts.Length == 3
            ? new RelationshipKey(parts[0], parts[1], parts[2])
            : throw new FormatException($"'{key}' is not a relationship key of the form source|target|kind.");
    }
}

/// <summary>
/// What deleting a document removed, and the entities and relationships it left with empty provenance. What happens
/// to those orphans is Chapter 13's decision.
/// </summary>
public sealed record DeletionResult(
    string DocumentId, IReadOnlyList<string> RemovedTextUnitIds,
    IReadOnlyList<string> OrphanedEntityIds, IReadOnlyList<RelationshipKey> OrphanedRelationships);

public interface IGraphStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken);
    Task UpsertDocumentsAsync(IReadOnlyList<Document> documents, CancellationToken cancellationToken);
    Task UpsertTextUnitsAsync(IReadOnlyList<TextUnit> units, CancellationToken cancellationToken);
    Task UpsertEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken cancellationToken);
    Task UpsertRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken cancellationToken);
    Task UpsertMentionsAsync(IReadOnlyList<MentionEdge> mentions, CancellationToken cancellationToken);
    Task<Neighbourhood> GetNeighbourhoodAsync(NeighbourhoodQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProvenanceRecord>> GetProvenanceAsync(string entityId, CancellationToken cancellationToken);
    Task<DeletionResult> DeleteDocumentAsync(string documentId, CancellationToken cancellationToken);

    // Chapter 11: replaces every community, membership and parent link in one transaction (a rerun renumbers ids).
    Task ReplaceCommunitiesAsync(IReadOnlyList<GraphCommunity> communities, CancellationToken cancellationToken);

    // Chapter 12: upserts reports (and HAS_REPORT on Neo4j); reports have no foreign key, so they outlive a re-cluster.
    Task UpsertCommunityReportsAsync(IReadOnlyList<CommunityReport> reports, CancellationToken cancellationToken);

    // Chapter 13: deletes the candidates that are still unsupported when it runs (Listings 13.10 and 13.11): relationships
    // with an empty text-unit list, then entities with no MENTIONS edge together with their remaining relationships.
    Task RemoveOrphansAsync(DeletionResult candidates, CancellationToken cancellationToken);

    // Chapter 13: the same guards without the candidate filter, for whatever a crashed update left behind; it also
    // retires community reports that no stored community holds any more (and their embeddings with them).
    Task SweepOrphansAsync(CancellationToken cancellationToken);

    // Chapter 14: one capped hop from a frontier (Listings 14.2 and 14.3). RELATED is walked in both directions; each
    // frontier entity keeps at most fetchPerEntity edges by weight, except that a service's pinned kinds (OWNS, LEADS)
    // always come back. pinnedOnly returns the pinned kinds only.
    Task<IReadOnlyList<FetchedEdge>> GetNeighbourhoodAsync(IReadOnlyList<string> frontier, IReadOnlyList<string> pinnedKinds,
        int fetchPerEntity, bool pinnedOnly, CancellationToken cancellationToken);

    // Chapter 14: text units by id, with the metadata citations resolve to (document, section paths, pages, ACL group).
    Task<IReadOnlyList<TextUnit>> GetTextUnitsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    // Chapter 14: the MENTIONS edges into these entities.
    Task<IReadOnlyList<MentionEdge>> GetMentionsAsync(IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken);

    // Chapter 14 (local search's report pool), then Chapter 15's global search: the community tree and the reports a
    // stored community holds.
    Task<CommunityReportSet> GetCommunityReportsAsync(CancellationToken cancellationToken);

    // Chapter 17: the keyword leg (Listings 17.1 and 17.3). The store builds its query from the question with
    // KeywordQuery (never from a model), filters by access scope before the limit and returns ids by score.
    Task<IReadOnlyList<KeywordHit>> SearchTextUnitsAsync(string question, IReadOnlyCollection<string> scopes, int limit,
        CancellationToken cancellationToken);

    // Chapter 20: like DeleteDocumentAsync, but from text-unit ids, leaving the document node in place (quarantine):
    // removes the units, their vectors and MENTIONS, strips the ids from RELATED provenance and reports the orphans.
    Task<DeletionResult> DeleteTextUnitsAsync(IReadOnlyList<string> unitIds, CancellationToken cancellationToken);
}

/// <summary>Chapter 17: one keyword-leg hit, a text unit and its BM25 (Neo4j) or ts_rank_cd (PostgreSQL) score.</summary>
public sealed record KeywordHit(string TextUnitId, double Score);

/// <summary>Chapter 14: the stored hierarchy (members sorted, natural id order) and every report a stored community holds.</summary>
public sealed record CommunityReportSet(IReadOnlyList<GraphCommunity> Communities, IReadOnlyList<CommunityReport> Reports);
