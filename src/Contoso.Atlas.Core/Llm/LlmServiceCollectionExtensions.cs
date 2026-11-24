using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

        // Chapter 13, Listing 13.4: only the extraction client, which makes every indexing chat call, persists to disk;
        // the answering and judge clients keep Chapter 4's in-memory cache
        services.AddOptions<IndexingOptions>().Bind(config.GetSection(IndexingOptions.SectionName));
        services.AddSingleton(sp => new FileDistributedCache(
            sp.GetRequiredService<IOptions<IndexingOptions>>().Value.CachePath));   // Atlas:Indexing:CachePath
        services.TryAddSingleton<UsageCounter>();                               // token sums for the run record
        services.TryAddSingleton<CacheCounters>();                              // Chapter 18: cache hits and misses per key
        services.AddOptions<ServingOptions>().Bind(config.GetSection(ServingOptions.SectionName))   // Chapter 19
            .Validate(o => o.SlotsPerModel > 0, "Atlas:Serving:SlotsPerModel must equal the server's OLLAMA_NUM_PARALLEL (2).");
        services.TryAddSingleton<SlotGates>();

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
                .Use((inner, sp) => new ConfigureOptionsChatClient(inner, o =>
                {
                    if (key == "answering") AnswerSampling.ApplyTo(o);          // Chapter 18: the ask request's seed and temperature
                    OllamaChatDefaults.Apply(o, Settings(sp, key));
                }))
                .UseLogging()
                .Use((inner, sp) => new CacheCountingChatClient(inner, sp.GetRequiredService<CacheCounters>(), key, inside: false))   // Chapter 18
                // Listing 4.7; Chapter 13 picks the store by client key and adds the chunker version to the key
                .Use((inner, sp) => new DistributedCachingChatClient(inner, key == "extraction"
                        ? sp.GetRequiredService<FileDistributedCache>()
                        : sp.GetRequiredService<IDistributedCache>())
                    {
                        CacheKeyAdditionalValues =
                            [Settings(sp, key).Digest, "atlas-cache@v1", StructureAwareChunker.Version],
                    })
                .Use((inner, sp) => new CacheCountingChatClient(inner, sp.GetRequiredService<CacheCounters>(), key, inside: true))
                // Chapter 19: just inside the cache and outside telemetry, so a hit never takes a slot and a span measures the call alone
                .Use((inner, sp) => new SlotGateChatClient(inner, sp.GetRequiredService<SlotGates>().For(Settings(sp, key).Model)))
                .Use((inner, sp) => new UsageCountingChatClient(inner, sp.GetRequiredService<UsageCounter>()))   // inside the cache: hits add nothing
                .UseOpenTelemetry(sourceName: TelemetrySourceName,
                    configure: otel => otel.EnableSensitiveData = false)   // Chapter 19: content capture off, set in code
                .Use((inner, sp) => new TimeoutChatClient(inner, Settings(sp, key).Timeout));
        }

        services.AddEmbeddingGenerator(sp => new OllamaApiClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"),
                config["Atlas:Models:Embedding"]!))
            .UseOpenTelemetry(sourceName: TelemetrySourceName, configure: otel => otel.EnableSensitiveData = false);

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
