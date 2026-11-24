using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

public static class IndexingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the index run host: every stage from Chapters 5 to 12 (keyed clients, store, embeddings, extraction,
    /// resolution, reports), the hash-keyed stage outputs, the run store (from Chapter 19 also the queue: one run
    /// executes while one waits), the pipeline and <see cref="IndexWorker"/>, which polls the store for queued runs.
    /// Map the endpoints with MapIndexRuns (the API does, from Chapter 19).
    /// </summary>
    public static IServiceCollection AddAtlasIndexing(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<AtlasOptions>().Bind(config.GetSection(AtlasOptions.SectionName));
        services.AddAtlasLlm(config);
        services.AddAtlasGraphStore(config);
        services.AddAtlasEmbeddings(config);
        services.AddAtlasExtraction(config, promptsDirectory);
        services.AddAtlasResolution(config, promptsDirectory);
        services.AddAtlasReports(config, promptsDirectory);
        services.AddOptions<IndexingOptions>()
            .Validate(o => o.MaxDegreeOfParallelism > 0, "Atlas:Indexing:MaxDegreeOfParallelism must equal OLLAMA_NUM_PARALLEL (2).");

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new PromptsDirectory(promptsDirectory));
        services.AddSingleton(sp => new FileStageOutputStore(sp.GetRequiredService<IOptions<IndexingOptions>>().Value.OutputsPath));
        services.AddSingleton<IStageOutputStore>(sp => sp.GetRequiredService<FileStageOutputStore>());
        services.TryAddSingleton<IRunConfigurationSource, LiveRunConfigurationSource>();
        services.AddSingleton<IndexRunStore>();
        services.AddSingleton<IndexRunContextAccessor>();

        services.AddSingleton<ParseStage>();
        services.AddSingleton<ChunkStage>();
        services.AddSingleton<ExtractStage>();
        services.AddSingleton<ResolveStage>();
        services.AddSingleton<LoadStage>();
        services.AddSingleton<ClusterStage>();
        services.AddSingleton<ReportStage>();
        services.AddSingleton<EmbedStage>();
        services.AddSingleton<StageRunner>();
        services.AddSingleton<ErasureCascade>();
        services.AddSingleton<IncrementalUpdate>();
        services.AddSingleton<QuarantineList>();                  // Chapter 20
        services.AddSingleton<ErasureLog>();
        services.AddSingleton<CacheErasure>();
        services.AddSingleton<IndexStages>();
        services.AddSingleton<QuarantineStep>();
        services.AddSingleton<IndexPipeline>();
        services.AddHostedService<IndexWorker>();
        return services;
    }

    /// <summary>
    /// Chapter 19, for the API: the run store and what a new run record needs (the live configuration source), without
    /// the stages or the worker. Needs AddAtlasLlm, AddAtlasGraphStore and AddAtlasEmbeddings.
    /// </summary>
    public static IServiceCollection AddAtlasIndexRunStore(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<AtlasOptions>().Bind(config.GetSection(AtlasOptions.SectionName));
        services.AddOptions<IndexingOptions>().Bind(config.GetSection(IndexingOptions.SectionName));
        services.AddOptions<ExtractionOptions>().Bind(config.GetSection(ExtractionOptions.SectionName));
        services.AddOptions<ResolutionOptions>().Bind(config.GetSection(ResolutionOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new PromptsDirectory(promptsDirectory));
        services.TryAddSingleton<IRunConfigurationSource, LiveRunConfigurationSource>();
        services.TryAddSingleton<IndexRunStore>();
        services.TryAddSingleton<QueryLeases>();
        return services;
    }

    /// <summary>
    /// Chapter 19: the GPU schedule batch work waits on before each model call (Atlas:Serving's batch window, query
    /// leases and quiet period). The Indexer host and Chapter 18's harness register it; the extract, report and embed
    /// stages call it when it is registered.
    /// </summary>
    public static IServiceCollection AddAtlasGpuSchedule(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<ServingOptions>().Bind(config.GetSection(ServingOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<GpuSchedule>();
        return services;
    }

    /// <summary>Checks the registrations a host needs before the first request (unused types are left lazy).</summary>
    internal static IReadOnlyList<Type> RequiredServices { get; } =
    [
        typeof(IndexRunStore), typeof(IndexPipeline), typeof(FileDistributedCache), typeof(UsageCounter),
        typeof(EntityExtractor), typeof(EntityResolver), typeof(ReportGenerator), typeof(IGraphStore), typeof(IVectorIndex),
    ];
}
