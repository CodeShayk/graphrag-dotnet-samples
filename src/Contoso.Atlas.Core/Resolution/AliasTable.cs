using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Core.Resolution;

public sealed record AliasEvidence(string DocumentId, string Quote);

public sealed record AliasRow(
    string Alias, string Type, string Canonical, IReadOnlyList<AliasEvidence> Evidence,
    IReadOnlySet<string>? OnlyInDocuments = null,
    IReadOnlySet<string>? ExceptInDocuments = null);

/// <summary>Chapter 14: a canonical entity an alias in a question can mean, and the alias as the table writes it.</summary>
public sealed record AliasCandidate(string EntityId, string Surface);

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

    /// <summary>
    /// Chapter 14: every canonical entity an alias in <paramref name="question"/> can mean, ignoring scope (a question
    /// has no document), so "ROS" yields both RouteOptimizer and the Return Order Service. The question goes through
    /// Chapter 8's normalizer, each alias must match a whole run of tokens ("Route-Opt", "route opt" and "Route
    /// Optimization Service" reach their rows), and an all-capital alias such as ROS or DW matches only in capitals.
    /// </summary>
    public IReadOnlyList<AliasCandidate> CandidatesIn(string question)
    {
        var raw = EntityNameNormalizer.Tokens(question);
        var lower = raw.Select(t => t.ToLowerInvariant()).ToList();
        var found = new List<AliasCandidate>();
        foreach (var row in Rows)
        {
            var aliasRaw = EntityNameNormalizer.Tokens(row.Alias);
            if (aliasRaw.Count == 0) continue;
            bool capitals = row.Alias.Any(char.IsLetter) && row.Alias == row.Alias.ToUpperInvariant();
            var alias = capitals ? aliasRaw : [.. aliasRaw.Select(t => t.ToLowerInvariant())];
            var tokens = capitals ? raw : lower;
            for (int i = 0; i + alias.Count <= tokens.Count; i++)
            {
                if (!alias.Select((t, j) => t == tokens[i + j]).All(x => x)) continue;
                found.Add(new AliasCandidate(EntityNameNormalizer.EntityId(row.Type, row.Canonical), row.Alias));
                break;
            }
        }
        return [.. found.DistinctBy(c => c.EntityId)];
    }
}
