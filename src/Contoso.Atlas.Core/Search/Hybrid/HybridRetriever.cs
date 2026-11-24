using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Search.Quality;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Hybrid;

/// <summary>Atlas:Search:Hybrid (Section 17.2): candidates per leg (20) and the RRF constant k (60).</summary>
public sealed class HybridSearchOptions
{
    public int CandidatesPerLeg { get; set; } = 20;
    public int RrfK { get; set; } = 60;

    /// <summary>
    /// Atlas:Search:Hybrid:Enabled (default true). False keeps Chapter 14's text-unit ranking with no keyword or vector
    /// leg, so Chapter 18 can measure fusion against its absence (the local-unfused configuration).
    /// </summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// What fusion did for one question: the identifiers it found, the keyword hits pinned ahead because they name one,
/// every fused unit with its per-leg ranks, and each leg's ids.
/// </summary>
public sealed record HybridTrace(IReadOnlyList<string> Identifiers, IReadOnlyList<string> Pinned, IReadOnlyList<FusedUnit> Fused,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Legs)
{
    /// <summary>The final order: pinned units, then the fused list without them.</summary>
    public IReadOnlyList<string> Order => [.. Pinned.Concat(Fused.Select(f => f.TextUnitId).Where(id => !Pinned.Contains(id)))];
}

/// <summary>
/// Section 17.2: three legs of up to CandidatesPerLeg text-unit ids each, fused by rank. The vector leg searches the
/// text-unit vectors with the question vector seed matching already computed ("search_query: " prefix), the keyword
/// leg runs the store's full-text query (Listing 17.1 or 17.3), and the graph leg takes the units behind Chapter 14's
/// ranked neighbourhood in that chapter's order. Every leg is filtered by access scope; the vector leg over-fetches
/// threefold before the filter. Keyword hits whose text names one of the question's identifiers are pinned ahead of
/// the fused list. Two store queries, no chat call.
/// </summary>
public sealed class HybridRetriever(IGraphStore store, IVectorIndex vectors, IOptions<HybridSearchOptions> options,
    ILogger<HybridRetriever> logger)
{
    public const string Vector = "vector", Keyword = "keyword", Graph = "graph";

    private static readonly AsyncLocal<bool> Suppressed = new();

    /// <summary>False when Atlas:Search:Hybrid:Enabled is false or a <see cref="Suppress"/> scope is open.</summary>
    public bool Enabled => options.Value.Enabled && !Suppressed.Value;

    /// <summary>Chapter 18's local-unfused configuration: fusion off for the questions answered inside the scope.</summary>
    public static IDisposable Suppress()
    {
        var previous = Suppressed.Value;
        Suppressed.Value = true;
        return new Restore(previous);
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Suppressed.Value = previous;
    }

    public async Task<(IReadOnlyList<TextUnit> Units, HybridTrace Trace)> FuseAsync(string question,
        IReadOnlyList<TextUnit> graphRanked, ReadOnlyMemory<float> questionVector, IReadOnlySet<string> accessScope,
        CancellationToken ct)
    {
        var o = options.Value;
        int n = o.CandidatesPerLeg;
        var known = new Dictionary<string, TextUnit>(StringComparer.Ordinal);
        foreach (var u in graphRanked) known.TryAdd(u.Id, u);

        var vectorIds = new List<string>();
        await foreach (var hit in vectors.SearchAsync(VectorTarget.TextUnits, questionVector, n * 3, ct))
            vectorIds.Add(hit.Id);
        var keywordIds = (await store.SearchTextUnitsAsync(question, [.. accessScope], n, ct)).Select(h => h.TextUnitId).ToList();

        var missing = vectorIds.Concat(keywordIds).Where(id => !known.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
            foreach (var u in await store.GetTextUnitsAsync(missing, ct)) known.TryAdd(u.Id, u);

        bool Visible(string id) => known.TryGetValue(id, out var u) && accessScope.Contains(u.AclGroup);
        var legs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [Vector] = [.. vectorIds.Where(Visible).Distinct(StringComparer.Ordinal).Take(n)],
            [Keyword] = [.. keywordIds.Where(Visible).Distinct(StringComparer.Ordinal).Take(n)],
            [Graph] = [.. graphRanked.Where(u => accessScope.Contains(u.AclGroup)).Select(u => u.Id).Take(n)],
        };
        var fused = ReciprocalRankFusion.Fuse(legs, o.RrfK);

        // A document the user named is evidence they asked for: its keyword hits go first, in keyword order.
        var identifiers = KeywordQuery.Identifiers(question);
        var pinned = legs[Keyword].Where(id => identifiers.Any(i => Anchors.ContainsWord(known[id].Text, i))).ToList();
        var trace = new HybridTrace(identifiers, pinned, fused, legs);

        logger.LogInformation("hybrid.fused {Question} pinned [{Pinned}] top [{Fused}]", question, string.Join(", ", pinned),
            string.Join("; ", fused.Take(10).Select(f => $"{f.TextUnitId} {f.Score:F4} {string.Join(",", f.Ranks.Select(r => $"{r.Key}:{r.Value}"))}")));
        return ([.. trace.Order.Select(id => known[id])], trace);
    }
}
