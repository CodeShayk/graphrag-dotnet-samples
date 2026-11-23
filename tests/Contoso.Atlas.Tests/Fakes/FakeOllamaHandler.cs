using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Contoso.Atlas.Tests.Fakes;

/// <summary>
/// Stands in for the Ollama server behind the "ollama" HttpClient: records every request body and answers
/// /api/chat with a native (non-OpenAI) response whose content comes from <see cref="Reply"/>.
/// </summary>
public sealed class FakeOllamaHandler : HttpMessageHandler
{
    public List<JsonObject> ChatRequests { get; } = [];

    public int Requests { get; private set; }

    public Func<JsonObject, string> Reply { get; set; } = _ => "ok";

    /// <summary>When set, every request fails with this status code.</summary>
    public HttpStatusCode? FailWith { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        if (FailWith is { } status) return new HttpResponseMessage(status);

        var body = request.Content is null ? new JsonObject() : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        if (request.RequestUri!.AbsolutePath != "/api/chat")
            return new HttpResponseMessage(HttpStatusCode.NotFound);

        ChatRequests.Add(body);
        var reply = new JsonObject
        {
            ["model"] = body["model"]?.GetValue<string>(),
            ["created_at"] = "2026-03-02T09:00:00Z",
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = Reply(body) },
            ["done"] = true,
            ["done_reason"] = "stop",
            ["prompt_eval_count"] = 120,
            ["eval_count"] = 12,
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(reply.ToJsonString(JsonSerializerOptions.Default) + "\n", Encoding.UTF8, "application/x-ndjson"),
        };
    }
}
