using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Contoso.Atlas.Core.Llm;

public sealed class StructuredCaller(ILogger<StructuredCaller> logger)
{
    public async Task<T?> GetValidatedAsync<T>(IChatClient chat, List<ChatMessage> messages,
        Func<T, IReadOnlyList<string>> validate, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            ChatResponse<T> response =
                await chat.GetResponseAsync<T>(messages, cancellationToken: cancellationToken);

            if (response.FinishReason == ChatFinishReason.Length)
                throw new InvalidOperationException("Output hit the length limit; retry with a smaller unit.");

            IReadOnlyList<string> errors = response.TryGetResult(out var result)
                ? validate(result!)
                : ["The reply did not match the requested JSON schema."];
            if (errors.Count == 0) return result;

            logger.LogWarning("Attempt {Attempt} failed validation: {Errors}", attempt, errors);
            messages = [.. messages,
                new ChatMessage(ChatRole.Assistant, response.Text),
                new ChatMessage(ChatRole.User, "Your reply broke these rules:\n- "
                    + string.Join("\n- ", errors) + "\nReturn the corrected JSON only.")];
        }
        return default;    // the caller quarantines the input
    }
}
