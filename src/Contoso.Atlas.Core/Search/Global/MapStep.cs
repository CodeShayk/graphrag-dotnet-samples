using System.ComponentModel;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Search.Global;

public sealed record MapPointDraft(
    [property: Description("One key point that helps answer the question")] string Description,
    [property: Description("0-100: how much this point helps answer the question")] int Score,
    [property: Description("Finding handles such as F3 that support the point")] List<string> Sources);

public sealed record MapDraft(List<MapPointDraft> Points);

/// <summary>A point that survived the checks, with the findings its handles resolved to.</summary>
public sealed record MapPoint(string Description, int Score, IReadOnlyList<FindingRef> Findings, int Batch, int Position);

/// <summary>Content failures, counted by reason; unsupplied handles are counted even when the point survives on others.</summary>
public sealed class MapDrops
{
    public int Unsupported { get; set; }
    public int OutOfRange { get; set; }
    public int ZeroScore { get; set; }
    public int UnsuppliedHandles { get; set; }

    public void Add(MapDrops other)
    {
        Unsupported += other.Unsupported;
        OutOfRange += other.OutOfRange;
        ZeroScore += other.ZeroScore;
        UnsuppliedHandles += other.UnsuppliedHandles;
    }
}

/// <summary>One map call's outcome: kept points and drops, or a structural failure the caller splits on.</summary>
public sealed record MapBatchResult(MapBatch Batch, string? Failure, IReadOnlyList<MapPoint> Points, MapDrops Drops)
{
    public bool Succeeded => Failure is null;

    public static MapBatchResult Ok(MapBatch batch, IReadOnlyList<MapPoint> points, MapDrops drops) => new(batch, null, points, drops);

    public static MapBatchResult Failed(MapBatch batch, string reason) => new(batch, reason, [], new MapDrops());
}

/// <summary>Listing 15.3: one map call through the answering client, checked structurally and point by point.</summary>
public sealed class MapStep(
    [FromKeyedServices("answering")] IChatClient answering,   // atlas-qwen3-16k, num_ctx 16384, think off (Chapter 4)
    GlobalPrompts prompts, TruncationProbe probe, TokenCounter tokens, IOptions<GlobalSearchOptions> options)
{
    public const int LoadedContext = 16384;

    private int _calls;

    /// <summary>Map calls made so far (splits included), for the footer.</summary>
    public int Calls => _calls;

    /// <summary>The answering client's options (num_ctx 16384 and thinking off come from Chapter 4's layer) with room for five points.</summary>
    private ChatOptions Options => new() { MaxOutputTokens = options.Value.MapReserveTokens };

    public async Task<MapBatchResult> RunBatchAsync(MapBatch batch, string question, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        var (messages, text, handles) = prompts.RenderMap(batch, question);
        ChatResponse<MapDraft> response =
            await answering.GetResponseAsync<MapDraft>(messages, Options, cancellationToken: ct);

        ProbeVerdict verdict = probe.Check(tokens.Count(text), response.Usage?.InputTokenCount, LoadedContext);
        if (verdict.Suspect || response.FinishReason == ChatFinishReason.Length
            || !response.TryGetResult(out MapDraft? draft) || draft is not { Points: { } drafted })
            return MapBatchResult.Failed(batch, verdict.Suspect ? verdict.Reason : "length-or-unparseable");

        var kept = new List<MapPoint>();
        var drops = new MapDrops();
        for (int i = 0; i < drafted.Count; i++)
        {
            MapPointDraft? p = drafted[i];
            if (p is null || string.IsNullOrWhiteSpace(p.Description)) { drops.Unsupported++; continue; }
            if (p.Score is < 0 or > 100) { drops.OutOfRange++; continue; }
            if (p.Score == 0) { drops.ZeroScore++; continue; }
            string[] sources = p.Sources?.OfType<string>().ToArray() ?? [];   // drops null handles
            drops.UnsuppliedHandles += sources.Count(h => !handles.ContainsKey(h));
            List<FindingRef> refs = [.. sources.Where(handles.ContainsKey).Select(h => handles[h]).Distinct()];
            if (refs.Count == 0) { drops.Unsupported++; continue; }
            kept.Add(new MapPoint(p.Description.Trim(), p.Score, refs, batch.Index, i));
        }
        return MapBatchResult.Ok(batch, kept, drops);
    }
}
