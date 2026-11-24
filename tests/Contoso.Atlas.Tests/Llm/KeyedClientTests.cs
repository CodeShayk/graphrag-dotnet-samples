using System.Net;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Tests.Llm;

// Chapter 4: keyed clients, the middleware order, the cache-key recipe and the Ollama HTTP client.
// Ollama itself is replaced by FakeOllamaHandler under the "ollama" HttpClient, so the real OllamaApiClient
// and the real middleware run offline.
public sealed class KeyedClientTests
{
    // Chapter 13: the extraction client's cache is a folder on disk, so every provider gets a fresh one unless a test
    // shares one on purpose.
    private static Dictionary<string, string?> Config(string digest = "500a1f067a9f", string? cachePath = null) => new()
    {
        ["Atlas:Indexing:CachePath"] = cachePath ?? Path.Combine(Path.GetTempPath(), "atlas-tests", Guid.NewGuid().ToString("N")),
        ["Atlas:Ollama:Endpoint"] = "http://localhost:11434",
        ["Atlas:Models:Embedding"] = "nomic-embed-text",
        ["Atlas:Models:ExtractionModel"] = "atlas-qwen3-8k",
        ["Atlas:Models:AnsweringModel"] = "atlas-qwen3-16k",
        ["Atlas:Models:JudgeModel"] = "atlas-qwen3-16k",
        ["Atlas:Llm:extraction:Provider"] = "Ollama",
        ["Atlas:Llm:extraction:NumCtx"] = "8192",
        ["Atlas:Llm:extraction:Timeout"] = "00:05:00",
        ["Atlas:Llm:extraction:Digest"] = digest,
        ["Atlas:Llm:answering:NumCtx"] = "16384",
        ["Atlas:Llm:answering:Timeout"] = "00:10:00",
        ["Atlas:Llm:answering:Digest"] = digest,
        ["Atlas:Llm:judge:NumCtx"] = "16384",
        ["Atlas:Llm:judge:Timeout"] = "00:10:00",
        ["Atlas:Llm:judge:Digest"] = digest,
    };

    private static ServiceProvider Build(FakeOllamaHandler ollama, Dictionary<string, string?>? values = null,
        IDistributedCache? sharedCache = null, Action<IServiceCollection>? before = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values ?? Config()).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        if (sharedCache is not null) services.AddSingleton(sharedCache);
        before?.Invoke(services);
        services.AddAtlasLlm(config);
        services.AddHttpClient("ollama").ConfigurePrimaryHttpMessageHandler(() => ollama);
        return services.BuildServiceProvider();
    }

    private static List<ChatMessage> Messages(string version, string text = "RefundWorker calls Fabrikam Payments.") =>
    [
        new(ChatRole.System, $"prompt: {version}\nExtract the entities."),
        new(ChatRole.User, text),
    ];

    [Fact]
    public async Task ExtractionClient_SendsModelContextThinkingOffKeepAliveTemperatureAndSeed()
    {
        var ollama = new FakeOllamaHandler();
        using var provider = Build(ollama);
        var chat = provider.GetRequiredKeyedService<IChatClient>("extraction");

        await chat.GetResponseAsync(Messages("lab@v1"), cancellationToken: TestContext.Current.CancellationToken);

        var request = Assert.Single(ollama.ChatRequests);
        Assert.Equal("atlas-qwen3-8k", request["model"]!.GetValue<string>());
        Assert.False(request["think"]!.GetValue<bool>());
        Assert.Equal("10m", request["keep_alive"]!.ToString());
        var options = request["options"]!.AsObject();
        Assert.Equal(8192, options["num_ctx"]!.GetValue<int>());
        Assert.Equal(0, options["temperature"]!.GetValue<double>());
        Assert.Equal(42, options["seed"]!.GetValue<long>());
    }

    [Fact]
    public async Task AnsweringAndJudge_UseTheSixteenKModelAndContext()
    {
        var ollama = new FakeOllamaHandler();
        using var provider = Build(ollama);
        var ct = TestContext.Current.CancellationToken;

        await provider.GetRequiredKeyedService<IChatClient>("answering").GetResponseAsync("Who owns RouteOptimizer?", cancellationToken: ct);
        await provider.GetRequiredKeyedService<IChatClient>("judge").GetResponseAsync("Which answer is better?", cancellationToken: ct);

        Assert.All(ollama.ChatRequests, r =>
        {
            Assert.Equal("atlas-qwen3-16k", r["model"]!.GetValue<string>());
            Assert.Equal(16384, r["options"]!["num_ctx"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task Cache_RepeatIsAHit_AndAPromptVersionBumpIsAMiss()
    {
        var ollama = new FakeOllamaHandler();
        using var provider = Build(ollama);
        var chat = provider.GetRequiredKeyedService<IChatClient>("extraction");
        var ct = TestContext.Current.CancellationToken;

        await chat.GetResponseAsync(Messages("lab@v1"), cancellationToken: ct);
        Assert.Single(ollama.ChatRequests);
        var repeat = await chat.GetResponseAsync(Messages("lab@v1"), cancellationToken: ct);
        Assert.Single(ollama.ChatRequests);
        Assert.Equal("ok", repeat.Text);
        await chat.GetResponseAsync(Messages("lab@v2"), cancellationToken: ct);
        Assert.Equal(2, ollama.ChatRequests.Count);
    }

    [Fact]
    public async Task CacheKey_IncludesTheModelDigest()
    {
        // Chapter 13: the extraction client's shared store is the cache folder, so the three providers share one folder.
        var folder = Path.Combine(Path.GetTempPath(), "atlas-tests", Guid.NewGuid().ToString("N"));
        var ct = TestContext.Current.CancellationToken;
        var first = new FakeOllamaHandler();
        var second = new FakeOllamaHandler();

        using (var a = Build(first, Config(digest: "aaaaaaaaaaaa", cachePath: folder)))
            await a.GetRequiredKeyedService<IChatClient>("extraction").GetResponseAsync(Messages("lab@v1"), cancellationToken: ct);
        using (var b = Build(second, Config(digest: "aaaaaaaaaaaa", cachePath: folder)))
            await b.GetRequiredKeyedService<IChatClient>("extraction").GetResponseAsync(Messages("lab@v1"), cancellationToken: ct);
        using (var c = Build(second, Config(digest: "bbbbbbbbbbbb", cachePath: folder)))
            await c.GetRequiredKeyedService<IChatClient>("extraction").GetResponseAsync(Messages("lab@v1"), cancellationToken: ct);

        Assert.Single(first.ChatRequests);    // first call reaches the model
        Assert.Single(second.ChatRequests);   // same digest: hit; new digest: miss
    }

    [Fact]
    public async Task CallerOverridesTemperatureAndSeed_ButNotTheOllamaOptions()
    {
        var ollama = new FakeOllamaHandler();
        using var provider = Build(ollama);
        var options = new ChatOptions { Temperature = 0.7f, Seed = 7 };
        options.AdditionalProperties = new() { ["num_ctx"] = 4096 };

        await provider.GetRequiredKeyedService<IChatClient>("answering")
            .GetResponseAsync("Summarize ADR-0051.", options, TestContext.Current.CancellationToken);

        var sent = Assert.Single(ollama.ChatRequests)["options"]!;
        Assert.Equal(0.7, sent["temperature"]!.GetValue<double>(), 3);
        Assert.Equal(7, sent["seed"]!.GetValue<long>());
        Assert.Equal(16384, sent["num_ctx"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("Atlas:Llm:extraction:Digest", "")]
    [InlineData("Atlas:Llm:extraction:NumCtx", "0")]
    [InlineData("Atlas:Llm:extraction:Timeout", "00:15:00")]
    [InlineData("Atlas:Models:ExtractionModel", "")]
    public void Settings_FailValidation_WithTheKeyInTheMessage(string key, string value)
    {
        var values = Config();
        values[key] = value;
        using var provider = Build(new FakeOllamaHandler(), values);

        var ex = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get("extraction"));
        Assert.StartsWith("Atlas:Llm:extraction needs a model, NumCtx, a Timeout under the 15-minute backstop", ex.Message);
    }

    [Fact]
    public void HostedProvider_NeedsAnApiKeyFromConfiguration_AndSkipsTheOllamaOptions()
    {
        var values = Config();
        values["Atlas:Llm:answering:Provider"] = "OpenAI";
        values["Atlas:Llm:answering:Digest"] = "";
        values["Atlas:Models:AnsweringModel"] = "gpt-4.1-mini";
        using (var withoutKey = Build(new FakeOllamaHandler(), values))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => withoutKey.GetRequiredKeyedService<IChatClient>("answering"));
            Assert.Equal("Set Atlas:Llm:OpenAI:ApiKey in user-secrets.", ex.Message);
        }

        values["Atlas:Llm:OpenAI:ApiKey"] = "test-key-not-real";
        using var withKey = Build(new FakeOllamaHandler(), values);
        var metadata = withKey.GetRequiredKeyedService<IChatClient>("answering").GetService<ChatClientMetadata>();
        Assert.Equal("openai", metadata?.ProviderName);

        var options = new ChatOptions();
        OllamaChatDefaults.Apply(options, new LlmClientSettings { Provider = "OpenAI", Model = "gpt-4.1-mini", NumCtx = 16384 });
        Assert.Equal("gpt-4.1-mini", options.ModelId);
        Assert.Equal(42, options.Seed);
        Assert.Null(options.AdditionalProperties);
    }

    [Fact]
    public async Task OllamaHttpClient_HasTheBackstop_AndDoesNotRetryInheritedFailures()
    {
        // Simulate a host whose service defaults add the standard resilience handler (with retries) to every client.
        var ollama = new FakeOllamaHandler { FailWith = HttpStatusCode.InternalServerError };
        using var provider = Build(ollama, before: s => s.ConfigureHttpClientDefaults(h => h.AddStandardResilienceHandler()));

        var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("ollama");
        Assert.Equal(TimeSpan.FromMinutes(15), http.Timeout);
        Assert.Equal(new Uri("http://localhost:11434"), http.BaseAddress);

        using var response = await http.PostAsync("/api/chat", new StringContent("{}"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, ollama.Requests);        // no retry: inherited handlers were removed
    }

    [Fact]
    public void EmbeddingGenerator_IsRegisteredWithoutCacheOrTimeout()
    {
        using var provider = Build(new FakeOllamaHandler());
        var generator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
        Assert.Null(generator.GetService<DistributedCachingChatClient>());
        Assert.Equal("Atlas.Llm", LlmServiceCollectionExtensions.TelemetrySourceName);
        Assert.Equal(["extraction", "answering", "judge"], LlmServiceCollectionExtensions.Keys);
    }
}
