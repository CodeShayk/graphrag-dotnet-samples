using System.Net;
using System.Text;
using System.Text.Json;
using Contoso.Atlas.Labs.Chapter03;
using Contoso.Atlas.Tests.Fakes;

namespace Contoso.Atlas.Tests.Llm;

// Chapter 3: derived models, the throughput lab's request and stats, and the canary experiment.
public sealed class RuntimeLabTests
{
    [Theory]
    [InlineData("atlas-qwen3-8k.Modelfile", 8192)]
    [InlineData("atlas-qwen3-16k.Modelfile", 16384)]
    public void Modelfiles_DeriveFromQwen3AndBakeInTheContext(string file, int numCtx)
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "modelfiles", file))
            .Where(l => !l.StartsWith('#') && l.Trim().Length > 0)
            .ToArray();
        Assert.Equal(["FROM qwen3:8b", $"PARAMETER num_ctx {numCtx}"], lines);
    }

    [Fact]
    public void ChatStats_MapOllamaFields_AndComputeRatesFromNanoseconds()
    {
        var stats = JsonSerializer.Deserialize<OllamaChatStats>(
            """{"model":"atlas-qwen3-8k","prompt_eval_count":1200,"prompt_eval_duration":800000000,"eval_count":256,"eval_duration":6400000000,"done":true}""")!;

        Assert.Equal(1500, stats.PrefillTokensPerSecond, 6);
        Assert.Equal(40, stats.DecodeTokensPerSecond, 6);
    }

    [Fact]
    public async Task Throughput_PostsNativeChatRequests_WithContextThinkingOffAndCappedOutput()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434") };

        var (calls, _) = await ThroughputLab.RunAsync(http, "atlas-qwen3-8k", 8192, ["a", "b", "c", "d"], 2, TestContext.Current.CancellationToken);

        Assert.Equal(4, calls.Length);
        Assert.Equal(4, handler.Bodies.Count);
        Assert.True(handler.MaxConcurrent <= 2);
        Assert.All(handler.Paths, p => Assert.Equal("/api/chat", p));
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var root = body.RootElement;
        Assert.Equal("atlas-qwen3-8k", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.GetProperty("think").GetBoolean());
        Assert.Equal("10m", root.GetProperty("keep_alive").GetString());
        Assert.Equal(8192, root.GetProperty("options").GetProperty("num_ctx").GetInt32());
        Assert.Equal(256, root.GetProperty("options").GetProperty("num_predict").GetInt32());
    }

    [Fact]
    public async Task Canary_PlantsThreeCanariesAtStartMiddleAndEnd_AndSendsModelAndContext()
    {
        var chat = new FakeChatClient();
        var chunks = Enumerable.Range(0, 10).Select(i => $"chunk {i}").ToList();

        var result = await CanaryExperiment.RunAsync(chat, "qwen3:8b", chunks, 4096, TestContext.Current.CancellationToken);

        var (messages, options) = Assert.Single(chat.Calls);
        var parts = Assert.Single(messages).Text.Split("\n\n");
        var canaryPositions = parts.Select((p, i) => (p, i)).Where(x => x.p.StartsWith("CANARY-", StringComparison.Ordinal)).Select(x => x.i).ToList();
        Assert.Equal(3, canaryPositions.Count);
        Assert.Equal(1, canaryPositions[0]);                                      // near the start
        Assert.InRange(canaryPositions[1], 4, 8);                                // in the middle
        Assert.Equal(parts.Length - 2, canaryPositions[2]);                      // near the end, before the instruction
        Assert.All(canaryPositions, i => Assert.Equal(19, parts[i].Length));     // CANARY- plus 12 hex characters
        Assert.StartsWith("List every string beginning with CANARY-", parts[^1], StringComparison.Ordinal);

        Assert.Equal("qwen3:8b", options!.ModelId);
        Assert.Equal(4096, options.AdditionalProperties!["num_ctx"]);
        Assert.Equal(false, options.AdditionalProperties["think"]);
        Assert.Contains(" -> ok", result);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private int _inFlight;

        public List<string> Bodies { get; } = [];

        public List<string> Paths { get; } = [];

        public int MaxConcurrent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            lock (Bodies)
            {
                MaxConcurrent = Math.Max(MaxConcurrent, now);
                Paths.Add(request.RequestUri!.AbsolutePath);
            }
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            await Task.Delay(20, cancellationToken);
            Interlocked.Decrement(ref _inFlight);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"prompt_eval_count":100,"prompt_eval_duration":100000000,"eval_count":10,"eval_duration":200000000}""",
                    Encoding.UTF8, "application/json"),
            };
        }
    }
}
