using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Contoso.Atlas.Core.Resolution;

public static class ResolutionServiceCollectionExtensions
{
    /// <summary>
    /// Registers entity resolution: the adjudication and summarization prompts from <paramref name="promptsDirectory"/>,
    /// Atlas:Resolution options, Adjudicator, DescriptionSummarizer, EntityResolver and GraphBuilder. Needs AddAtlasLlm
    /// (the keyed "extraction" client and the embedding generator).
    /// </summary>
    public static IServiceCollection AddAtlasResolution(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<ResolutionOptions>().Bind(config.GetSection(ResolutionOptions.SectionName));
        services.AddOptions<TruncationProbeOptions>().Bind(config.GetSection("Atlas:TruncationProbe"));
        services.TryAddSingleton<TruncationProbe>();
        services.AddAtlasChunking();
        services.TryAddSingleton(_ => AdjudicationPrompt.Load(promptsDirectory));
        services.TryAddSingleton(_ => SummaryPrompt.Load(promptsDirectory));
        services.TryAddSingleton<Adjudicator>();
        services.TryAddSingleton<DescriptionSummarizer>();
        services.TryAddSingleton<EntityResolver>();
        services.TryAddSingleton<GraphBuilder>();
        return services;
    }
}
