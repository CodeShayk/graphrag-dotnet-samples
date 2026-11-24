using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OllamaSharp;

namespace Contoso.Atlas.Core.Embeddings;

public static class EmbeddingServiceCollectionExtensions
{
    /// <summary>
    /// Registers Atlas:Embedding (model from Atlas:Models:Embedding), the token counter, EmbeddingInputs and
    /// EmbeddingBatcher. When nothing has registered an embedding generator yet (AddAtlasLlm does), registers Chapter 4's
    /// uncached Ollama generator on the "ollama" HttpClient. Vector indexes come with AddAtlasGraphStore.
    /// </summary>
    public static IServiceCollection AddAtlasEmbeddings(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<EmbeddingOptions>()
            .Bind(config.GetSection(EmbeddingOptions.SectionName))
            .PostConfigure(o => o.Model = config["Atlas:Models:Embedding"] is { Length: > 0 } model ? model : o.Model)
            .Validate(o => o.MaxInputTokens > 0 && o.BatchSize > 0 && o.Dimensions > 0,
                "Atlas:Embedding needs positive MaxInputTokens, BatchSize and Dimensions.");
        services.AddAtlasChunking();
        services.TryAddSingleton<EmbeddingInputs>();
        services.TryAddSingleton<EmbeddingBatcher>();

        if (!services.Any(d => d.ServiceType == typeof(IEmbeddingGenerator<string, Embedding<float>>)))
        {
            services.AddOllamaHttpClient(config);
            services.AddEmbeddingGenerator(sp => new OllamaApiClient(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("ollama"),
                    config["Atlas:Models:Embedding"] is { Length: > 0 } model ? model : "nomic-embed-text"))
                .UseOpenTelemetry(sourceName: LlmServiceCollectionExtensions.TelemetrySourceName,
                    configure: otel => otel.EnableSensitiveData = false);   // Chapter 19: content capture off, set in code
        }
        return services;
    }
}
