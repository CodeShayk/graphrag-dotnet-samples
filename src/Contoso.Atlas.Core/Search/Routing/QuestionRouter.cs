using System.ComponentModel;
using Contoso.Atlas.Core.Search.Hybrid;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Core.Search.Routing;

/// <summary>The four mode names POST /api/ask/{mode} accepts; the router never chooses vector.</summary>
public static class AskModes
{
    public const string Vector = "vector", Local = "local", Global = "global", Drift = "drift";

    public static IReadOnlyList<string> All { get; } = [Vector, Local, Global, Drift];

    public static bool IsKnown(string? mode) => mode is not null && All.Contains(mode, StringComparer.Ordinal);
}

/// <summary>
/// One routing decision: the mode, the question type, what decided it (rule, classifier or forced), the reason, and
/// whether the question's identifiers are pinned ahead of the fused list.
/// </summary>
public sealed record RouteDecision(string Mode, QuestionType? Type, string DecidedBy, string Reason, bool PinIdentifiers);

/// <summary>A mode name outside the four, from POST /api/ask/{mode}; the endpoint answers 400.</summary>
public sealed class UnknownModeException(string mode)
    : ArgumentException($"Unknown mode '{mode}'. Use one of: {string.Join(", ", AskModes.All)}.");

/// <summary>prompts/router@v1.txt (Listing 17.6); the question is data inside &lt;question&gt; tags.</summary>
public sealed class RouterPrompt(string template)
{
    public const string FileName = "router@v1.txt";

    public string Template => template;

    public string Version { get; } = template.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    public static RouterPrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, FileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Render(string question) => template.Replace("{{question}}", Neutralize(question.Trim()), StringComparison.Ordinal);

    /// <summary>Copies of the question tags inside the question become [question] and [/question].</summary>
    public static string Neutralize(string text) =>
        text.Replace("</question>", "[/question]", StringComparison.OrdinalIgnoreCase)
            .Replace("<question>", "[question]", StringComparison.OrdinalIgnoreCase);
}

public sealed record RouterDraft(
    [property: Description("One of: lookup, entity, multi-hop, global, temporal")] string Type,
    [property: Description("One sentence explaining the choice")] string Reason);

/// <summary>
/// The classifier for questions no rule recognizes: one schema-constrained call on the answering client
/// (atlas-qwen3-16k, thinking off), so routing never loads the 8k model beside it.
/// </summary>
public sealed class RouterClassifier([FromKeyedServices("answering")] IChatClient answering, RouterPrompt prompt)
{
    public async Task<(QuestionType? Type, string Reason)> ClassifyAsync(string question, CancellationToken ct)
    {
        var response = await answering.GetResponseAsync<RouterDraft>([new ChatMessage(ChatRole.User, prompt.Render(question))],
            new ChatOptions { MaxOutputTokens = 200 }, cancellationToken: ct);
        if (!response.TryGetResult(out var draft) || draft is null) return (null, "classifier reply unparsed");
        return Parse(draft.Type) is { } type ? (type, draft.Reason?.Trim() ?? "") : (null, $"classifier named '{draft.Type}'");
    }

    public static QuestionType? Parse(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "lookup" => QuestionType.Lookup,
        "entity" => QuestionType.Entity,
        "multi-hop" or "multihop" or "multi_hop" => QuestionType.MultiHop,
        "global" => QuestionType.Global,
        "temporal" => QuestionType.Temporal,
        _ => null,
    };
}

/// <summary>
/// Section 17.3: rules first, the classifier for the rest, and a forced mode from POST /api/ask/{mode} that skips both.
/// Global questions go to global search, a rule's global cue plus an identifier goes to DRIFT, and everything else to
/// local search; an unparsed or unknown classifier reply also goes to local search. Every decision is logged as
/// route.decision with the mode, type, path and reason.
/// </summary>
public sealed class QuestionRouter(RuleRouter rules, RouterClassifier classifier, ILogger<QuestionRouter> log)
{
    public async Task<RouteDecision> ChooseAsync(string question, string? mode, CancellationToken ct)
    {
        RouteDecision decision;
        bool pin = KeywordQuery.Identifiers(question).Count > 0;
        if (mode is not null)
        {
            if (!AskModes.IsKnown(mode)) throw new UnknownModeException(mode);
            decision = new RouteDecision(mode, null, "forced", $"POST /api/ask/{mode}", pin);
        }
        else if (rules.TryRoute(question) is { } rule)
            decision = new RouteDecision(rule.Mode, rule.Type, "rule", rule.Reason, rule.PinIdentifiers);
        else
        {
            var (type, reason) = await classifier.ClassifyAsync(question, ct);
            decision = type == QuestionType.Global
                ? new RouteDecision(AskModes.Global, type, "classifier", reason, pin)
                : new RouteDecision(AskModes.Local, type, "classifier", type is null ? $"{reason}; local search" : reason, pin);
        }
        log.LogInformation("route.decision {Mode} {Type} {DecidedBy} {Reason} pin={Pin}", decision.Mode,
            decision.Type?.ToString() ?? "-", decision.DecidedBy, decision.Reason, decision.PinIdentifiers);
        return decision;
    }
}
