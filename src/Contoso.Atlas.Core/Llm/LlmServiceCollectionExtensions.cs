using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaSharp;
using OpenAI;

namespace Contoso.Atlas.Core.Llm;

public sealed class LlmClientSettings
{
    public string Provider { get; set; } = "Ollama";
    public string Model { get; set; } = "";
    public string Digest { get; set; } = "";
    public int NumCtx { get; set; }
    public TimeSpan Timeout { get; set; }
    public float Temperature { get; set; }
    public long Seed { get; set; } = 42;
}

public static partial class LlmServiceCollectionExtensions
{
    /// <summary>The ActivitySource name UseOpenTelemetry emits under; a tracer provider must AddSource it.</summary>
    public const string TelemetrySourceName = "Atlas.Llm";

    /// <summary>The cache-format version added to every response-cache key (Table 4.2).</summary>
    public const string CacheFormatVersion = "atlas-cache@v1";

    /// <summary>The keyed-client purposes: extraction, answering and judge.</summary>
    public static IReadOnlyCollection<string> Keys => ModelKeys.Keys;

    private static readonly Dictionary<string, string> ModelKeys = new()
    {
        ["extraction"] = "Atlas:Models:ExtractionModel",
        ["answering"] = "Atlas:Models:AnsweringModel",
        ["judge"] = "Atlas:Models:JudgeModel",
    };

    public static IServiceCollection AddAtlasLlm(this IServiceCollection services, IConfiguration config)
    {
        services.AddDistributedMemoryCache();
        services.AddOllamaHttpClient(config);                                   // Listing 4.6

        foreach (var (key, modelKey) in ModelKeys)
        {
            services.AddOptions<LlmClientSettings>(key)
                .Bind(config.GetSection($"Atlas:Llm:{key}"))
                .PostConfigure(s => s.Model = config[modelKey] ?? s.Model)
                .Validate(s => s.Model != "" && s.NumCtx > 0
                               && s.Timeout > TimeSpan.Zero && s.Timeout < TimeSpan.FromMinutes(15)
                               && (s.Provider != "Ollama" || s.Digest != ""),
                          $"Atlas:Llm:{key} needs a model, NumCtx, a Timeout under the 15-minute backstop " +
                          "and, for Ollama, Digest; " +
                          "update Digest whenever the model or tag changes.")
                .ValidateOnStart();

            services.AddKeyedChatClient(key, sp => CreateInnerClient(sp, key))  // Listing 4.8
                .Use((inner, sp) => new ConfigureOptionsChatClient(inner,
                    o => OllamaChatDefaults.Apply(o, Settings(sp, key))))
                .UseLogging()
                .Use((inner, sp) => new DistributedCachingChatClient(               // Listing 4.7
                        inner, sp.GetRequiredService<IDistributedCache>())
                    {
                        CacheKeyAdditionalValues = [Settings(sp, key).Digest, CacheFormatVersion],
                    })
                .UseOpenTelemetry(sourceName: TelemetrySourceName)
                .Use((inner, sp) => new TimeoutChatClient(inner, Settings(sp, key).Timeout));
        }

        services.AddEmbeddingGenerator(sp => new OllamaApiClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"),
                config["Atlas:Models:Embedding"]!))
            .UseOpenTelemetry(sourceName: TelemetrySourceName);

        return services;
    }

    private static LlmClientSettings Settings(IServiceProvider sp, string key) =>
        sp.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get(key);

    private static IChatClient CreateInnerClient(IServiceProvider sp, string key)
    {
        var s = Settings(sp, key);
        return s.Provider switch
        {
            "Ollama" => new OllamaApiClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"), s.Model),
            "OpenAI" => new OpenAIClient(sp.GetRequiredService<IConfiguration>()["Atlas:Llm:OpenAI:ApiKey"]
                    ?? throw new InvalidOperationException("Set Atlas:Llm:OpenAI:ApiKey in user-secrets."))
                .GetChatClient(s.Model).AsIChatClient(),
            _ => throw new InvalidOperationException($"Unknown provider '{s.Provider}' for '{key}'."),
        };
    }
}
