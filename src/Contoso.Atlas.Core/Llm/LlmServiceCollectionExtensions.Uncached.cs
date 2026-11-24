using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Core.Llm;

public static partial class LlmServiceCollectionExtensions
{
    /// <summary>
    /// Chapter 6: registers "<paramref name="key"/>-uncached", the same model and options layer as the keyed client
    /// (num_ctx, thinking off, temperature, seed, logging, telemetry, timeout) without the response cache, which would
    /// replay the first call's usage. Token-count probes such as the mismatch lab use it. Call after AddAtlasLlm.
    /// </summary>
    public static IServiceCollection AddAtlasUncachedChatClient(this IServiceCollection services, string key = "extraction")
    {
        if (!ModelKeys.ContainsKey(key))
            throw new ArgumentException($"Unknown client key '{key}'.", nameof(key));

        services.AddKeyedChatClient($"{key}-uncached", sp => CreateInnerClient(sp, key))
            .Use((inner, sp) => new ConfigureOptionsChatClient(inner,
                o => OllamaChatDefaults.Apply(o, Settings(sp, key))))
            .UseLogging()
            .UseOpenTelemetry(sourceName: TelemetrySourceName,
                configure: otel => otel.EnableSensitiveData = false)   // Chapter 19: content capture off, set in code
            .Use((inner, sp) => new TimeoutChatClient(inner, Settings(sp, key).Timeout));
        return services;
    }
}
