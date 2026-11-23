using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Contoso.Atlas.Core.Extraction;

public static class ExtractionServiceCollectionExtensions
{
    /// <summary>
    /// Registers the extraction stage: prompts from <paramref name="promptsDirectory"/>, Atlas:Extraction options,
    /// the truncation probe (Atlas:TruncationProbe) and EntityExtractor. Needs AddAtlasLlm (the keyed "extraction"
    /// client) and AddAtlasChunking (TokenCounter).
    /// </summary>
    public static IServiceCollection AddAtlasExtraction(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<ExtractionOptions>()
            .Bind(config.GetSection(ExtractionOptions.SectionName))
            .Validate(o => o.Gleanings >= 0, "Atlas:Extraction:Gleanings must be 0 or more.");
        services.AddOptions<TruncationProbeOptions>().Bind(config.GetSection("Atlas:TruncationProbe"));
        services.TryAddSingleton<TruncationProbe>();
        services.AddAtlasChunking();
        services.TryAddSingleton(_ => ExtractionPrompts.Load(promptsDirectory));
        services.TryAddSingleton<EntityExtractor>();
        return services;
    }
}
