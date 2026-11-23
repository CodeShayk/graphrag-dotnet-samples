using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Extraction;

public sealed partial class EntityExtractor(
    [FromKeyedServices("extraction")] IChatClient chat,   // atlas-qwen3-8k, num_ctx 8192, think off
    ExtractionPrompts prompts,
    TruncationProbe probe,
    TokenCounter counter,
    IOptions<ExtractionOptions> options)                  // Atlas:Extraction (Gleanings = 1)
{
    const int LoadedContext = 8192;
    const int MaxOutput = 2048;

    // The lab's per-unit record; it flows with the async calls of one ExtractTracedAsync, so units run in parallel safely.
    static readonly AsyncLocal<ExtractionTrace?> Trace = new();

    /// <summary>Extracts one unit and returns what happened along the way (calls, failures, drops, raw replies).</summary>
    public async Task<(UnitExtraction Extraction, ExtractionTrace Trace)> ExtractTracedAsync(TextUnit unit, CancellationToken ct)
    {
        var trace = new ExtractionTrace();
        Trace.Value = trace;
        try
        {
            return (await ExtractAsync(unit, ct), trace);
        }
        finally
        {
            Trace.Value = null;
        }
    }

    public async Task<UnitExtraction> ExtractAsync(TextUnit unit, CancellationToken ct)
    {
        try   // cancellation via ct still propagates
        {
            var accepted = new List<(string Text, Attempt Attempt)>();
            var first = await ExtractTextAsync(unit.Text, ct);
            if (first.Failure is null) accepted.Add((unit.Text, first));
            else
            {
                // Smaller input, same provenance: both halves keep the parent unit's id.
                foreach (string half in UnitSplitter.Halve(unit.Text))
                {
                    var part = await ExtractTextAsync(half, ct);
                    if (part.Failure is not null)
                        return UnitExtraction.Quarantined(unit.Id, part.Failure, part.Raw);
                    accepted.Add((half, part));
                }
            }

            var results = new List<ExtractionResult>();
            var claims = new List<ExtractedClaim>();
            foreach (var (text, attempt) in accepted)
            {
                var kept = await GleanAsync(text, attempt, options.Value.Gleanings, ct);   // Section 7.4
                results.Add(kept);
                if (kept.Entities.Any(e => e.Type is "PERSON" or "TEAM"))
                    claims.AddRange(await ExtractClaimsAsync(text, ct));                   // Section 7.5
            }
            return UnitExtraction.Ok(unit.Id, results.Aggregate(Merge), claims);
        }
        catch (TimeoutException)   // from Chapter 4's TimeoutChatClient, in any pass
        {
            return UnitExtraction.Quarantined(unit.Id, "timeout", "");
        }
    }

    async Task<Attempt> ExtractTextAsync(string text, CancellationToken ct)
    {
        var messages = prompts.Render(text);
        string body = UnitText.Body(text);            // the excerpt without its context line
        var attempt = await AttemptAsync(messages, body, ct);
        if (attempt.Failure is not null || attempt.Outcome!.Errors.Count == 0) return attempt;

        messages.Add(new(ChatRole.Assistant, attempt.Raw));
        messages.Add(new(ChatRole.User, "Correct these problems and return the full result:\n- "
            + string.Join("\n- ", attempt.Outcome.Errors)));
        if (Trace.Value is { } trace) trace.Corrections++;
        var corrected = await AttemptAsync(messages, body, ct);
        return corrected.Failure is null ? corrected : attempt;   // still-failing items are dropped
    }

    async Task<Attempt> AttemptAsync(List<ChatMessage> messages, string excerpt, CancellationToken ct)
    {
        int estimate = messages.Sum(m => counter.Count(m.Text));
        ChatResponse<ExtractionResult> response = await chat.GetResponseAsync<ExtractionResult>(
            messages, new ChatOptions { MaxOutputTokens = MaxOutput }, cancellationToken: ct);
        Record(response);

        ProbeVerdict verdict = probe.Check(estimate, response.Usage?.InputTokenCount, LoadedContext);
        if (verdict.Suspect)
            return Failed($"prompt-truncated: {verdict.Reason}", response.Text);
        if (response.FinishReason == ChatFinishReason.Length)
            return Failed("output-cut-off", response.Text);        // never repaired
        if (!TryParse(response, out var result, out bool stripped))
            return Failed("unparseable", response.Text);
        if (stripped && Trace.Value is { } trace) trace.Stripped++;
        return Attempt.Parsed(result, ExtractionValidator.Validate(result, excerpt), response.Text, stripped);
    }

    static Attempt Failed(string reason, string raw)
    {
        Trace.Value?.Failures.Add(reason.Split(':')[0]);
        return Attempt.Failed(reason, raw);
    }

    static void Record(ChatResponse response)
    {
        if (Trace.Value is not { } trace) return;
        trace.Calls++;
        trace.InputTokens += response.Usage?.InputTokenCount ?? 0;
        trace.OutputTokens += response.Usage?.OutputTokenCount ?? 0;
        trace.RawReplies.Add(response.Text);
    }

    static bool TryParse(ChatResponse<ExtractionResult> response, out ExtractionResult result, out bool stripped)
    {
        stripped = false;
        if (response.TryGetResult(out var parsed) && parsed is not null) { result = parsed; return true; }
        int end = response.Text.LastIndexOf("</think>", StringComparison.Ordinal);
        stripped = end >= 0;
        string json = stripped ? response.Text[(end + "</think>".Length)..] : response.Text;
        try { result = JsonSerializer.Deserialize<ExtractionResult>(json, AIJsonUtilities.DefaultOptions)!; }
        catch (JsonException) { result = null!; }
        return result is not null;
    }

    // Claims (Section 7.5): the same truncation, finish-reason and parse checks against ClaimResult. A failed claims
    // reply yields no claims and is counted; it doesn't quarantine the unit, whose entities already passed.
    async Task<List<ExtractedClaim>> ExtractClaimsAsync(string text, CancellationToken ct)
    {
        var trace = Trace.Value;
        if (trace is not null) { trace.ClaimsQualified = true; trace.ClaimCalls++; }

        var messages = prompts.RenderClaims(text);
        int estimate = messages.Sum(m => counter.Count(m.Text));
        ChatResponse<ClaimResult> response = await chat.GetResponseAsync<ClaimResult>(
            messages, new ChatOptions { MaxOutputTokens = MaxOutput }, cancellationToken: ct);
        if (trace is not null)
        {
            trace.Calls++;
            trace.InputTokens += response.Usage?.InputTokenCount ?? 0;
            trace.OutputTokens += response.Usage?.OutputTokenCount ?? 0;
        }

        string? failure =
            probe.Check(estimate, response.Usage?.InputTokenCount, LoadedContext) is { Suspect: true } v ? $"prompt-truncated: {v.Reason}"
            : response.FinishReason == ChatFinishReason.Length ? "output-cut-off"
            : null;
        ClaimResult? result = null;
        if (failure is null && !TryParseClaims(response, out result)) failure = "unparseable";
        if (failure is not null || result is null)
        {
            trace?.ClaimFailures.Add((failure ?? "unparseable").Split(':')[0]);
            return [];
        }

        var outcome = ExtractionValidator.ValidateClaims(result, UnitText.Body(text));
        if (trace is not null)
        {
            trace.ClaimsDropped.AddRange(outcome.Dropped);
            trace.ClaimDatesNulled += outcome.DatesNulled;
        }
        return [.. outcome.Kept];
    }

    static bool TryParseClaims(ChatResponse<ClaimResult> response, out ClaimResult? result)
    {
        if (response.TryGetResult(out result) && result is not null) return true;
        int end = response.Text.LastIndexOf("</think>", StringComparison.Ordinal);
        string json = end >= 0 ? response.Text[(end + "</think>".Length)..] : response.Text;
        try { result = JsonSerializer.Deserialize<ClaimResult>(json, AIJsonUtilities.DefaultOptions); }
        catch (JsonException) { result = null; }
        return result is not null;
    }
}
