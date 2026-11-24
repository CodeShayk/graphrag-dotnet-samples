using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.Quality;

namespace Contoso.Atlas.Core.Evaluation;

/// <summary>
/// Listing 18.6: GroundednessEvaluator from Microsoft.Extensions.AI.Evaluation.Quality, given the answer and the exact
/// context it was built from (local: the rendered context; global: the map points that reached the reduce and the
/// findings they cite). Null when the judge's reply couldn't be scored (a truncated call included).
/// </summary>
public sealed class GroundednessScorer([FromKeyedServices("judge")] IChatClient judge)
{
    private readonly GroundednessEvaluator evaluator = new();
    private readonly ChatConfiguration config = new(judge);

    public async Task<double?> ScoreAsync(
        string question, string answer, string suppliedContext, CancellationToken ct)
    {
        EvaluationResult result = await evaluator.EvaluateAsync(
            [new ChatMessage(ChatRole.User, question)],
            new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)),
            config,
            additionalContext: [new GroundednessEvaluatorContext(suppliedContext)],
            cancellationToken: ct);

        return result.Get<NumericMetric>(GroundednessEvaluator.GroundednessMetricName).Value;
    }
}
