using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Core.Resolution;

public sealed record AliasEvidence(string DocumentId, string Quote);

public sealed record AliasRow(
    string Alias, string Type, string Canonical, IReadOnlyList<AliasEvidence> Evidence,
    IReadOnlySet<string>? OnlyInDocuments = null,
    IReadOnlySet<string>? ExceptInDocuments = null);

public sealed class AliasTable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly ILookup<string, AliasRow> _byId;

    public AliasTable(IReadOnlyList<AliasRow> rows)
    {
        var missing = rows.Where(r => r.Evidence is not { Count: > 0 }
                                      || r.Evidence.Any(e => string.IsNullOrWhiteSpace(e.DocumentId) || string.IsNullOrWhiteSpace(e.Quote)))
                          .Select(r => $"{r.Type}:{r.Alias} -> {r.Canonical}").ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"Alias rows need evidence (a document id and a quote): {string.Join(", ", missing)}.");
        Rows = rows;
        _byId = rows.ToLookup(r => EntityNameNormalizer.EntityId(r.Type, r.Alias));
    }

    public IReadOnlyList<AliasRow> Rows { get; }

    /// <summary>Loads the curated alias file (corpus/atlas-corpus-v1.0/aliases.json).</summary>
    public static AliasTable Load(string path) =>
        new([.. (JsonSerializer.Deserialize<List<AliasRowFile>>(File.ReadAllText(path), Json)
                 ?? throw new InvalidOperationException($"'{path}' holds no alias rows."))
            .Select(r => new AliasRow(r.Alias, r.Type, r.Canonical, r.Evidence ?? [],
                r.OnlyInDocuments?.ToHashSet(StringComparer.Ordinal), r.ExceptInDocuments?.ToHashSet(StringComparer.Ordinal)))]);

    // The file's shape: scopes are JSON arrays.
    private sealed record AliasRowFile(string Alias, string Type, string Canonical, List<AliasEvidence>? Evidence,
        List<string>? OnlyInDocuments = null, List<string>? ExceptInDocuments = null);

    // True even when no row applies in a given document.
    public bool HasRowFor(string entityId) => _byId.Contains(entityId);

    // The canonical id for a mention, or null when no row applies in this document.
    public string? Resolve(string entityId, string documentId)
    {
        var targets = _byId[entityId]
            .Where(r => r.OnlyInDocuments?.Contains(documentId) ?? true)
            .Where(r => !(r.ExceptInDocuments?.Contains(documentId) ?? false))
            .Select(r => EntityNameNormalizer.EntityId(r.Type, r.Canonical))
            .Distinct().ToList();

        return targets.Count switch
        {
            0 => null,
            1 => targets[0],
            _ => throw new InvalidOperationException($"Alias rows for {entityId} overlap in {documentId}.")
        };
    }

    /// <summary>The canonical name a row gives an entity id, such as "Return Order Service" for service:return-order-service.</summary>
    public string? CanonicalName(string entityId) =>
        Rows.FirstOrDefault(r => EntityNameNormalizer.EntityId(r.Type, r.Canonical) == entityId)?.Canonical;

    /// <summary>
    /// Every pair of canonical entities one alias reaches in different scopes (the ROS rows reach RouteOptimizer and
    /// the Return Order Service). The resolver records each pair as kept apart, so no later tier joins them.
    /// </summary>
    public IEnumerable<(string A, string B, string Alias)> ScopedHomonyms() =>
        from g in _byId
        let targets = g.Select(r => EntityNameNormalizer.EntityId(r.Type, r.Canonical)).Distinct().Order(StringComparer.Ordinal).ToList()
        from a in targets
        from b in targets
        where string.CompareOrdinal(a, b) < 0
        select (a, b, g.Key);
}
