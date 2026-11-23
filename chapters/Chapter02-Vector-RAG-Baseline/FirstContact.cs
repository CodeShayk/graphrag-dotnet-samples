using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Labs.Chapter02;

public static class FirstContact
{
    public static async Task<ChatResponse> FirstContactAsync(IChatClient chat, CancellationToken ct)
    {
        var options = new ChatOptions { Temperature = 0f };
        options.AdditionalProperties ??= [];
        options.AdditionalProperties["think"] = false;
        // num_ctx is deliberately left at the server default. Section 2.6 shows what that costs.

        List<ChatMessage> messages =
        [
            new(ChatRole.System, "You answer questions about Contoso Logistics in one sentence."),
            new(ChatRole.User, "What is an incident postmortem for?")
        ];

        ChatResponse response = await chat.GetResponseAsync(messages, options, ct);
        Console.WriteLine(response.Text);
        Console.WriteLine($"input tokens: {response.Usage?.InputTokenCount}, output tokens: {response.Usage?.OutputTokenCount}");
        return response;
    }
}
