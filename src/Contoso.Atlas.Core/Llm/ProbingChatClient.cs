using Contoso.Atlas.Core.Chunking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Core.Llm;

/// <summary>
/// Chapter 18: Chapter 3's truncation probe around every judge call, including the ones GroundednessEvaluator makes
/// inside its own code. A suspect call is logged and its reply replaced by an empty one, so a pairwise judgment
/// becomes Unparsed and a groundedness score becomes no score: counted, never scored.
/// </summary>
public sealed class ProbingChatClient(IChatClient inner, TruncationProbe probe, TokenCounter tokens, int loadedContext, ILogger logger)
    : DelegatingChatClient(inner)
{
    public int Truncated { get; private set; }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var response = await base.GetResponseAsync(list, options, cancellationToken);
        var verdict = probe.Check(tokens.Count(string.Concat(list.Select(m => m.Text))), response.Usage?.InputTokenCount, loadedContext);
        if (!verdict.Suspect) return response;
        Truncated++;
        logger.LogWarning("judge.truncated {Reason}", verdict.Reason);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, "")) { Usage = response.Usage, FinishReason = response.FinishReason };
    }
}
