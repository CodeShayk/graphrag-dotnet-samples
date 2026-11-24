using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Contoso.Atlas.Core.Reports;

public static class ReportServiceCollectionExtensions
{
    /// <summary>
    /// Registers community reports: the prompt from <paramref name="promptsDirectory"/>, the context builder, the
    /// citation resolver, the generator, the run log and (unless one is already registered) a quarantine that only
    /// records in the run log. Needs AddAtlasLlm (the keyed "extraction" client) and AddAtlasGraphStore.
    /// </summary>
    public static IServiceCollection AddAtlasReports(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<TruncationProbeOptions>().Bind(config.GetSection("Atlas:TruncationProbe"));
        services.TryAddSingleton<TruncationProbe>();
        services.AddAtlasChunking();
        services.TryAddSingleton(_ => ReportPrompt.Load(promptsDirectory));
        services.TryAddSingleton<ReportRunLog>();
        services.TryAddSingleton<IReportQuarantine, LoggedReportQuarantine>();
        services.TryAddSingleton<ReportContextBuilder>();
        services.TryAddSingleton<CitationResolver>();
        services.TryAddSingleton<ReportGenerator>();
        services.TryAddSingleton<ScopedReportVariants>();                  // Chapter 20: mixed communities get a variant
        return services;
    }
}
