using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Contoso.Atlas.Labs.Chapter03;

public sealed record OllamaChatStats(
    [property: JsonPropertyName("prompt_eval_count")] int PromptEvalCount,
    [property: JsonPropertyName("prompt_eval_duration")] long PromptEvalNs,
    [property: JsonPropertyName("eval_count")] int EvalCount,
    [property: JsonPropertyName("eval_duration")] long EvalNs)
{
    public double PrefillTokensPerSecond => PromptEvalCount / (PromptEvalNs / 1e9);
    public double DecodeTokensPerSecond => EvalCount / (EvalNs / 1e9);
}

public static class ThroughputLab
{
    public static async Task<(OllamaChatStats[] Calls, TimeSpan Wall)> RunAsync(
        HttpClient http, string model, int numCtx, IReadOnlyList<string> prompts, int slots, CancellationToken ct)
    {
        var calls = new ConcurrentBag<OllamaChatStats>();
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(prompts,
            new ParallelOptions { MaxDegreeOfParallelism = slots, CancellationToken = ct },
            async (prompt, token) =>
            {
                var body = new
                {
                    model, stream = false, think = false, keep_alive = "10m",
                    messages = new[] { new { role = "user", content = prompt } },
                    options = new { num_ctx = numCtx, temperature = 0, num_predict = 256 },
                };
                using var response = await http.PostAsJsonAsync("/api/chat", body, token);
                response.EnsureSuccessStatusCode();
                calls.Add((await response.Content.ReadFromJsonAsync<OllamaChatStats>(token))!);
            });
        return (calls.ToArray(), clock.Elapsed);
    }
}
