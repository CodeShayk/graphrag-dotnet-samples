using System.Numerics.Tensors;
using Contoso.Atlas.Core.Extraction;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Resolution;

/// <summary>One text unit's validated extraction, with the provenance resolution needs.</summary>
public sealed record ExtractedUnit(
    string UnitId, string DocumentId, int ChunkIndex, int OverlapTokens, string AclGroup, DateOnly? SourceDate,
    string Text, ExtractionResult Result, IReadOnlyList<ClaimRecord> Claims, IReadOnlyList<string> Flags);

/// <summary>Atlas:Resolution: the fallback decision bands (when there are too few labelled pairs to calibrate) and tier 3's settings.</summary>
public sealed class ResolutionOptions
{
    public const string SectionName = "Atlas:Resolution";
    public double High { get; set; } = 0.92;
    public double Low { get; set; } = 0.80;
    public double HomonymCutoff { get; set; } = 0.60;
    public int NearestNeighbours { get; set; } = 10;
    public int EmbeddingBatchSize { get; set; } = 32;
}

public sealed record TierCount(int Tier, string Name, int Nodes, int Merges);

public sealed record ReviewItem(string EntityId, string? OtherId, string Reason);

public sealed record PossibleHomonym(string EntityId, double LowestCosine, IReadOnlyList<string> DocumentIds);

/// <summary>A blocked pair as the lab writes it: ids, cosine, signals and the band it fell in.</summary>
public sealed record PairRecord(string A, string B, string Type, double Cosine, bool Support, bool InitialsOnly,
    bool QualifierConflict, CandidateDecision Decision);

public sealed class ResolutionRun
{
    public required List<Mention> Mentions { get; init; }
    public required MergeLog Log { get; init; }
    public List<TierCount> Tiers { get; } = [];
    public List<ReviewItem> Review { get; } = [];
    public List<PossibleHomonym> Homonyms { get; } = [];
    public List<PairRecord> Pairs { get; } = [];
    public int EmbeddingCalls { get; set; }
    public int AdjudicationCalls { get; set; }

    /// <summary>Where each id absorbed by a tier 3 or 4 merge went.</summary>
    internal Dictionary<string, string> Redirects { get; } = new(StringComparer.Ordinal);

    /// <summary>Documents behind each id after tier 1 (before the alias rows split or join anything).</summary>
    public Dictionary<string, IReadOnlyList<string>> Tier1Documents { get; } = [];
}

/// <summary>
/// Resolves mentions (one extracted entity in one text unit) to canonical entity ids through four tiers of rising
/// cost: exact match on the normalized name, the scoped alias table, embedding similarity within type blocks, and
/// LLM adjudication of the middle band. Every merge is logged with its evidence and the mentions it moved.
/// </summary>
public sealed class EntityResolver(IEmbeddingGenerator<string, Embedding<float>> embedder, Adjudicator adjudicator)
{
    /// <summary>Tier 1: every extracted entity becomes a mention whose id is its type plus its normalized name.</summary>
    public static List<Mention> Mentions(IEnumerable<ExtractedUnit> units) =>
        [.. units.SelectMany(u => u.Result.Entities.Select((e, i) =>
        {
            var id = EntityNameNormalizer.EntityId(e.Type, e.Name);
            return new Mention($"{u.UnitId}:{i}", u.UnitId, u.DocumentId, e.Name.Trim(), e.Type, e.Description ?? "",
                u.Flags.Count > 0, id, id);
        }))];

    /// <summary>The survivor of a tier 3 or 4 merge: more mentions, then the ordinally smaller id, so reruns keep ids.</summary>
    public static string Survivor(string a, int mentionsA, string b, int mentionsB) =>
        mentionsA != mentionsB ? (mentionsA > mentionsB ? a : b) : (string.CompareOrdinal(a, b) <= 0 ? a : b);

    public async Task<ResolutionRun> ResolveAsync(IReadOnlyList<ExtractedUnit> units, AliasTable aliases, MergeLog log,
        ResolutionThresholds thresholds, ResolutionOptions options, CancellationToken ct)
    {
        var run = new ResolutionRun { Mentions = Mentions(units), Log = log };
        var mentions = run.Mentions;
        var dates = units.GroupBy(u => u.DocumentId).ToDictionary(g => g.Key, g => g.First().SourceDate);

        // ---- Tier 1: exact match on the normalized name.
        foreach (var g in mentions.GroupBy(m => m.OriginalId))
            run.Tier1Documents[g.Key] = [.. g.Select(m => m.DocumentId).Distinct().Order(StringComparer.Ordinal)];
        run.Tiers.Add(new(1, "exact match on normalized name", Count(mentions), 0));

        // ---- Tier 2: the curated alias table, scoped by document.
        foreach (var (a, b, alias) in aliases.ScopedHomonyms())
            if (!log.IsKeptApart(a, b))
                log.KeepApart(a, b, 2, null, $"alias {alias} reaches both in different document scopes");

        var frozen = new HashSet<string>(StringComparer.Ordinal);
        int tier2 = 0;
        foreach (var group in mentions.Select((m, i) => (Mention: m, Index: i))
                     .Select(x => (x.Index, x.Mention, Target: aliases.Resolve(x.Mention.OriginalId, x.Mention.DocumentId)))
                     .GroupBy(x => (x.Mention.OriginalId, x.Target)))
        {
            var (original, target) = group.Key;
            if (target is null)
            {
                if (!aliases.HasRowFor(original)) continue;
                frozen.Add(original);                                         // a row exists but not for these documents
                foreach (var doc in group.Select(x => x.Mention.DocumentId).Distinct())
                    run.Review.Add(new(original, null, $"alias row exists but doesn't apply in {doc}"));
                continue;
            }
            if (target == original) continue;
            foreach (var x in group) mentions[x.Index] = x.Mention with { CanonicalId = target };
            var rows = aliases.Rows.Where(r => EntityNameNormalizer.EntityId(r.Type, r.Alias) == original
                                               && EntityNameNormalizer.EntityId(r.Type, r.Canonical) == target).ToList();
            log.Record(new MergeLogEntry($"t2:{original}->{target}", MergeLogKind.Merge, log.Clock.GetUtcNow(), 2, target, original,
                null, null, $"alias row {string.Join("; ", rows.Select(r => $"'{r.Alias}' -> '{r.Canonical}'"))}",
                [.. rows.SelectMany(r => r.Evidence.Select(e => e.DocumentId)).Distinct()],
                [.. group.Select(x => x.Mention.MentionId)]));
            tier2++;
        }
        run.Tiers.Add(new(2, "curated alias table", Count(mentions), tier2));

        // ---- Tier 3: embedding similarity within type blocks.
        var candidates = mentions.Where(m => !frozen.Contains(m.CanonicalId)).GroupBy(m => m.CanonicalId).ToList();
        var vectors = await VectorsAsync(candidates, options.EmbeddingBatchSize, run, ct);
        await FindHomonymsAsync(mentions, options, run, ct);

        var blocked = Block(vectors.Values.ToList(), options.NearestNeighbours)
            .Where(p => !log.IsKeptApart(Members(mentions, p.A.Id), Members(mentions, p.B.Id)))   // never scored
            .Select(p => CandidateScorer.Score(p.A, p.B))
            .Select(p => (Pair: p, Decision: CandidateScorer.Decide(p, thresholds)))
            .ToList();
        run.Pairs.AddRange(blocked.Select(x => new PairRecord(x.Pair.A.Id, x.Pair.B.Id, x.Pair.A.Type, x.Pair.Cosine,
            x.Pair.Support, x.Pair.InitialsOnly, x.Pair.QualifierConflict, x.Decision)));

        int tier3 = 0;
        foreach (var (pair, _) in blocked.Where(x => x.Decision == CandidateDecision.Merge).OrderByDescending(x => x.Pair.Cosine))
        {
            if (TryMerge(run, pair.A.Id, pair.B.Id, 3, pair.Cosine, null,
                    $"cosine {pair.Cosine:F3} at or above High {thresholds.High:F3}, with lexical support"))
                tier3++;
        }
        run.Tiers.Add(new(3, "embedding similarity within blocks", Count(mentions), tier3));

        // ---- Tier 4: LLM adjudication of the middle band, one pair at a time, in id order.
        int tier4 = 0;
        foreach (var (pair, _) in blocked.Where(x => x.Decision == CandidateDecision.Adjudicate)
                     .OrderBy(x => x.Pair.A.Id, StringComparer.Ordinal).ThenBy(x => x.Pair.B.Id, StringComparer.Ordinal))
        {
            var (a, b) = (Root(run, pair.A.Id), Root(run, pair.B.Id));
            if (a == b) continue;
            if (log.IsKeptApart(Members(mentions, a), Members(mentions, b)))
            {
                run.Review.Add(new(a, b, "a merge would join groups that are kept apart"));
                continue;
            }

            var verdict = await adjudicator.AdjudicateAsync(Record(mentions, a, dates), Record(mentions, b, dates), ct);
            run.AdjudicationCalls++;
            switch (verdict.Verdict)
            {
                case Verdict.Same:
                    if (TryMerge(run, a, b, 4, pair.Cosine, "same", verdict.Reason)) tier4++;
                    break;
                case Verdict.Different:
                    log.KeepApart(a, b, 4, "different", verdict.Reason);
                    break;
                default:
                    run.Review.Add(new(a, b, $"unsure: {verdict.Reason}"));
                    break;
            }
        }
        run.Tiers.Add(new(4, "LLM adjudication", Count(mentions), tier4));
        return run;
    }

    private static int Count(List<Mention> mentions) => mentions.Select(m => m.CanonicalId).Distinct().Count();

    // The current canonical id of whatever an id was merged into.
    private static string Root(ResolutionRun run, string id)
    {
        while (run.Redirects.TryGetValue(id, out var next)) id = next;
        return id;
    }

    // Every id that has joined a group: its canonical id and the original ids of its mentions.
    private static IReadOnlyCollection<string> Members(List<Mention> mentions, string canonicalId) =>
        [.. mentions.Where(m => m.CanonicalId == canonicalId).Select(m => m.OriginalId).Append(canonicalId).Distinct()];

    private static bool TryMerge(ResolutionRun run, string a, string b, int tier, double? score, string? verdict, string reason)
    {
        var mentions = run.Mentions;
        var (rootA, rootB) = (Root(run, a), Root(run, b));
        if (rootA == rootB) return false;
        var (groupA, groupB) = (Members(mentions, rootA), Members(mentions, rootB));
        if (run.Log.IsKeptApart(groupA, groupB))
        {
            run.Review.Add(new(rootA, rootB, "a merge would join groups that are kept apart"));
            return false;
        }

        var survivor = Survivor(rootA, mentions.Count(m => m.CanonicalId == rootA), rootB, mentions.Count(m => m.CanonicalId == rootB));
        var absorbed = survivor == rootA ? rootB : rootA;
        var moved = new List<string>();
        for (var i = 0; i < mentions.Count; i++)
        {
            if (mentions[i].CanonicalId != absorbed) continue;
            mentions[i] = mentions[i] with { CanonicalId = survivor };
            moved.Add(mentions[i].MentionId);
        }
        run.Redirects[absorbed] = survivor;
        run.Log.Record(new MergeLogEntry($"t{tier}:{absorbed}->{survivor}", MergeLogKind.Merge, run.Log.Clock.GetUtcNow(), tier,
            survivor, absorbed, score, verdict, reason,
            [.. mentions.Where(m => m.CanonicalId == survivor).Select(m => m.DocumentId).Distinct().Order(StringComparer.Ordinal)],
            moved));
        return true;
    }

    private static EntityRecord Record(List<Mention> mentions, string id, IReadOnlyDictionary<string, DateOnly?> dates)
    {
        var group = mentions.Where(m => m.CanonicalId == id).ToList();
        var descriptions = group.Select(m => m.Description).Where(d => d.Length > 0).Distinct().Take(3);
        var sources = group.Select(m => m.DocumentId).Distinct().Order(StringComparer.Ordinal).Take(5)
            .Select(d => dates.GetValueOrDefault(d) is { } date ? $"{d} ({date:yyyy-MM-dd})" : d);
        return new EntityRecord(DisplayName(group), group[0].Type, string.Join(" / ", descriptions), string.Join(", ", sources));
    }

    /// <summary>The most frequent spelling among an entity's mentions (ties: ordinal order).</summary>
    public static string DisplayName(IEnumerable<Mention> group) =>
        group.GroupBy(m => m.Name).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;

    /// <summary>One embedding per entity: name plus up to three descriptions, with the search_document prefix, 32 inputs a call.</summary>
    public async Task<Dictionary<string, EntityVector>> VectorsAsync(
        IEnumerable<IGrouping<string, Mention>> groups, int batchSize, ResolutionRun? run, CancellationToken ct)
    {
        var list = groups.OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        var inputs = list.Select(g => EmbeddingInput(DisplayName(g), g.Select(m => m.Description))).ToList();
        var embeddings = await EmbedAsync(inputs, batchSize, run, ct);
        return list.Select((g, i) => new EntityVector(g.Key, g.First().Type.ToUpperInvariant(),
                g.Select(m => EntityNameNormalizer.Normalize(m.Name, m.Type)).Append(g.Key[(g.Key.IndexOf(':') + 1)..]).ToHashSet(),
                embeddings[i]))
            .ToDictionary(v => v.Id);
    }

    public static string EmbeddingInput(string name, IEnumerable<string> descriptions) =>
        $"search_document: {name}: {string.Join(" ", descriptions.Where(d => d.Length > 0).Distinct().Take(3))}".TrimEnd();

    private async Task<List<ReadOnlyMemory<float>>> EmbedAsync(List<string> inputs, int batchSize, ResolutionRun? run, CancellationToken ct)
    {
        var vectors = new List<ReadOnlyMemory<float>>(inputs.Count);
        foreach (var batch in inputs.Chunk(Math.Max(1, batchSize)))
        {
            var result = await embedder.GenerateAsync(batch, cancellationToken: ct);
            if (run is not null) run.EmbeddingCalls++;
            vectors.AddRange(result.Select(e => e.Vector));
        }
        return vectors;
    }

    // Blocking: same type only; within a type, pairs whose names share a non-generic token, or where either is among
    // the other's k nearest neighbours by cosine.
    private static List<(EntityVector A, EntityVector B)> Block(List<EntityVector> entities, int k)
    {
        var pairs = new HashSet<(string, string)>();
        var byId = entities.ToDictionary(e => e.Id);
        foreach (var type in entities.GroupBy(e => e.Type))
        {
            var members = type.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
            foreach (var a in members)
            {
                var nearest = members.Where(b => b.Id != a.Id)
                    .OrderByDescending(b => TensorPrimitives.CosineSimilarity(a.Vector.Span, b.Vector.Span))
                    .ThenBy(b => b.Id, StringComparer.Ordinal).Take(k);
                var lexical = members.Where(b => b.Id != a.Id && a.Names.Any(x => b.Names.Any(y => CandidateScorer.SharesToken(x, y))));
                foreach (var b in nearest.Concat(lexical))
                    pairs.Add(string.CompareOrdinal(a.Id, b.Id) < 0 ? (a.Id, b.Id) : (b.Id, a.Id));
            }
        }
        return [.. pairs.Order().Select(p => (byId[p.Item1], byId[p.Item2]))];
    }

    // An id whose mentions come from several documents, with per-document descriptions far apart, may be two things.
    private async Task FindHomonymsAsync(List<Mention> mentions, ResolutionOptions options, ResolutionRun run, CancellationToken ct)
    {
        var multi = mentions.GroupBy(m => m.CanonicalId)
            .Where(g => g.Select(m => m.DocumentId).Distinct().Count() > 1)
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        foreach (var g in multi)
        {
            var perDocument = g.GroupBy(m => m.DocumentId).OrderBy(d => d.Key, StringComparer.Ordinal).ToList();
            var vectors = await EmbedAsync([.. perDocument.Select(d => EmbeddingInput(DisplayName(d), d.Select(m => m.Description)))],
                options.EmbeddingBatchSize, run, ct);
            var lowest = 1.0;
            for (var i = 0; i < vectors.Count; i++)
                for (var j = i + 1; j < vectors.Count; j++)
                    lowest = Math.Min(lowest, TensorPrimitives.CosineSimilarity(vectors[i].Span, vectors[j].Span));
            if (lowest < options.HomonymCutoff)
                run.Homonyms.Add(new(g.Key, lowest, [.. perDocument.Select(d => d.Key)]));
        }
    }
}
