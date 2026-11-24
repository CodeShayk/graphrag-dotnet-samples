using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Quality;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Indexer.Pipeline;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Api;

/// <summary>One server-sent event: route, sentence, cached, done, refusal or declined.</summary>
public sealed record AskEvent(string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null);

/// <summary>
/// Listing 19.4: route, answer from the cache or prepare in the chosen mode, stream the answering call, and send each
/// sentence only after it passes the citation gate. The truncation probe can only mark the answer suspect at the end;
/// a refused, suspect or mid-index-run answer isn't cached. The token from the endpoint (RequestAborted) reaches every
/// retrieval step and the streaming call. One instance per request.
/// </summary>
public sealed class AskStream(QuestionRouter router, IEnumerable<IAskMode> askModes, AnswerCache answers,
    [FromKeyedServices("answering")] IChatClient answering, CitationGate citationGate, IndexRunStore runs, QueryLeases leases,
    IServingRun serving, TruncationProbe probe, ILogger<AskStream> log, Core.Security.DerivedVisibilityFilter? visibility = null)
{
    private readonly Dictionary<string, IAskMode> modes = askModes.ToDictionary(m => m.Name, StringComparer.Ordinal);
    private readonly StreamingGate gate = new(citationGate);

    /// <summary>Chapter 19's --ignore-cancellation lab (Development only): global search's map calls ignore the token.</summary>
    public bool IgnoreMapCancellation { get; set; }

    public async IAsyncEnumerable<SseItem<AskEvent>> RunAsync(AskRequest request,
        AccessScope scope, string? mode, [EnumeratorCancellation] CancellationToken ct)
    {
        using var lease = await leases.AcquireAsync(ct);                   // questions win (Section 19.1)
        var root = Activity.Current;
        RouteDecision route;
        using (AnswerSampling.Use(request.Seed, request.Temperature))
            route = await router.ChooseAsync(request.Question, mode, ct); // whitelisted modes
        bool scopedVariants = visibility is not null;                     // Chapter 20
        root?.SetTag("atlas.route.mode", route.Mode);
        root?.SetTag("atlas.route.reason", route.Reason);
        yield return Item(new AskEvent("route", Data: route));

        if (AskAccess.Decline(route.Mode, scope, scopedVariants) is { } decline)
        {
            yield return Item(new AskEvent("declined", Text: decline));
            yield break;
        }

        answers.IndexRunId = await serving.CurrentRunIdAsync(ct);
        root?.SetTag("atlas.index.run_id", answers.IndexRunId);
        if (answers.TryGet(request.Question, scope, route.Mode, out var cached))
        {
            yield return Item(new AskEvent("cached", Data: cached));
            yield break;
        }

        // Retrieval, global map calls or DRIFT follow-ups all happen here, with ct.
        PreparedAnswer prepared;
        using (AnswerSampling.Use(request.Seed, request.Temperature))
        using (AccessScope.Use(scope))                                    // Chapter 20: global and DRIFT read it
        {
            GlobalAskMode.IgnoreMapCancellation.Value = IgnoreMapCancellation;
            prepared = await modes[route.Mode].PrepareAsync(request.Question, scope, ct);
            GlobalAskMode.IgnoreMapCancellation.Value = false;
        }
        prepared.IndexInFlight = await runs.IsRunInFlightAsync(ct);
        prepared.Probe = probe;
        root?.SetTag("atlas.index_in_flight", prepared.IndexInFlight);
        if (prepared.Messages.Count == 0)
        {
            var nothing = prepared.Finish([], gate.Counts);
            yield return AskAccess.IsPermissionDecline(true, prepared, scope, scopedVariants)
                ? Item(new AskEvent("declined", Data: nothing.Footer, Text: AskAccess.PermissionDecline))
                : Item(new AskEvent("refusal", Data: nothing.Footer, Text: nothing.Text));
            yield break;
        }

        var buffer = new SentenceBuffer();
        var kept = new List<string>();
        if (request.Seed is { } seed) prepared.Options.Seed = seed;            // explicit, so the cache key sees them
        if (request.Temperature is { } temperature) prepared.Options.Temperature = temperature;

        await foreach (var update in answering.GetStreamingResponseAsync(
                           prepared.Messages, prepared.Options, ct))
        {
            prepared.Observe(update);                   // collects UsageContent for the probe
            foreach (var sentence in buffer.Append(update.Text))
                if (!prepared.Gated || gate.CheckSentence(sentence, prepared.Context).Kept)
                {
                    kept.Add(sentence);
                    yield return Item(new AskEvent("sentence", Text: sentence));
                }
        }
        foreach (var sentence in buffer.Flush())        // the final partial sentence, through the same check
            if (!prepared.Gated || gate.CheckSentence(sentence, prepared.Context).Kept)
            {
                kept.Add(sentence);
                yield return Item(new AskEvent("sentence", Text: sentence));
            }

        var final = prepared.Finish(kept, gate.Counts); // refusal when nothing survived
        root?.SetTag("atlas.probe.suspect", final.ProbeSuspect);
        root?.SetTag("atlas.gate.kept", final.Gate.Kept);
        log.LogInformation("ask.done {Mode} refused={Refused} suspect={Suspect} inFlight={InFlight} {Gate}", route.Mode,
            final.Refused, final.ProbeSuspect, prepared.IndexInFlight, final.Gate);
        if (!final.Refused && !final.ProbeSuspect && !prepared.IndexInFlight) // refused, suspect or mid-run: not cached
            answers.Store(request.Question, scope, route.Mode, final);
        if (AskAccess.IsPermissionDecline(final.Refused, prepared, scope, scopedVariants))
            yield return Item(new AskEvent("declined", Data: final.Footer, Text: AskAccess.PermissionDecline));
        else
            yield return Item(new AskEvent(final.Refused ? "refusal" : "done", Data: final.Footer));
    }

    static SseItem<AskEvent> Item(AskEvent e) => new(e, e.Kind);
}
