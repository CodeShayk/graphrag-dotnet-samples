using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Labs.Chapter03;

/// <summary>Plants three random canaries at the start, middle and end of a long prompt and asks which survive.</summary>
public static class CanaryExperiment
{
    public static async Task<string> RunAsync(
        IChatClient chat, string model, IReadOnlyList<string> chunks, int numCtx, CancellationToken ct)
    {
        string[] canaries = [.. Enumerable.Range(0, 3).Select(_ => $"CANARY-{Guid.NewGuid():N}"[..19])];
        var parts = chunks.ToList();
        parts.Add(canaries[2]);                      // near the end
        parts.Insert(parts.Count / 2, canaries[1]);  // in the middle
        parts.Insert(1, canaries[0]);                // near the start
        parts.Add("List every string beginning with CANARY- that you can see, one per line.");
        var options = new ChatOptions
        {
            ModelId = model,                         // plain qwen3:8b or a derived model
            Temperature = 0f,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = false, ["num_ctx"] = numCtx },
        };
        var response = await chat.GetResponseAsync(string.Join("\n\n", parts), options, ct);
        return $"{string.Join(", ", canaries)} -> {response.Text}";
    }
}
