using Contoso.Atlas.Core.Chunking;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Extraction;

public sealed record ContinuationAnswer(bool MoreRemain);

public sealed partial class EntityExtractor
{
    async Task<ExtractionResult> GleanAsync(
        string text, Attempt accepted, int maxGleanings, CancellationToken ct)
    {
        var all = accepted.Outcome!.Kept;
        RecordFirstPass(accepted);
        string body = UnitText.Body(text);                             // validate without the context line
        var conversation = prompts.Render(text);                       // system + context + excerpt
        conversation.Add(new(ChatRole.Assistant, accepted.Raw));       // the accepted reply only

        for (int pass = 1; pass <= maxGleanings; pass++)
        {
            conversation.Add(new(ChatRole.User, prompts.Gleaning));
            if (Trace.Value is { } trace) trace.GleaningCalls++;
            var attempt = await AttemptAsync(conversation, body, ct);  // same probe, length, parse checks
            if (attempt.Failure is not null) break;                    // keep what we have; counted

            // Merge the unvalidated reply, then validate: endpoints may come from the first pass.
            var merged = ExtractionValidator.Validate(Merge(all, attempt.Result!), body).Kept;
            if (merged.Entities.Count == all.Entities.Count &&
                merged.Relationships.Count == all.Relationships.Count) break;   // nothing new
            all = merged;
            conversation.Add(new(ChatRole.Assistant, attempt.Raw));

            if (pass == maxGleanings) break;                           // no check after the last pass
            conversation.Add(new(ChatRole.User, prompts.Continuation));
            if (Trace.Value is { } traced) { traced.ContinuationCalls++; traced.Calls++; }
            var check = await chat.GetResponseAsync<ContinuationAnswer>(
                conversation, new ChatOptions { MaxOutputTokens = 32 }, cancellationToken: ct);  // one boolean
            if (!check.TryGetResult(out var answer) || answer is null || !answer.MoreRemain) break;
            conversation.Add(new(ChatRole.Assistant, check.Text));
        }
        return all;
    }

    /// <summary>
    /// Combines two results: entities deduplicated by name and type, relationships by source and target, ignoring
    /// case. The first occurrence wins. Used for gleaning passes and for the two halves of a split unit.
    /// </summary>
    public static ExtractionResult Merge(ExtractionResult a, ExtractionResult b)
    {
        var entities = new List<ExtractedEntity>();
        var seenEntities = new HashSet<(string, string)>();
        foreach (var e in (a.Entities ?? []).Concat(b.Entities ?? []))
        {
            if (e is null) continue;
            if (seenEntities.Add(((e.Name ?? "").Trim().ToUpperInvariant(), (e.Type ?? "").Trim().ToUpperInvariant())))
                entities.Add(e);
        }

        var relationships = new List<ExtractedRelationship>();
        var seenRelationships = new HashSet<(string, string)>();
        foreach (var r in (a.Relationships ?? []).Concat(b.Relationships ?? []))
        {
            if (r is null) continue;
            if (seenRelationships.Add(((r.Source ?? "").Trim().ToUpperInvariant(), (r.Target ?? "").Trim().ToUpperInvariant())))
                relationships.Add(r);
        }
        return new ExtractionResult(entities, relationships);
    }

    // The lab scores the first pass against the post-gleaning result of the same conversation.
    static void RecordFirstPass(Attempt accepted)
    {
        if (Trace.Value is not { } trace) return;
        trace.FirstPass = trace.FirstPass is null ? accepted.Outcome!.Kept : Merge(trace.FirstPass, accepted.Outcome!.Kept);
        trace.Dropped.AddRange(accepted.Outcome!.Dropped);
    }
}
