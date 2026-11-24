using System.Threading.Channels;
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
    /// resolution, reports), the hash-keyed stage outputs, the run store, the request channel (capacity 1: one run
    /// executes while one waits), the pipeline and <see cref="IndexWorker"/>. Map the endpoints with MapIndexRuns.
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
        services.AddSingleton(_ => Channel.CreateBounded<IndexRunRequest>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true }));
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
        services.AddSingleton<IndexPipeline>();
        services.AddHostedService<IndexWorker>();
        return services;
    }

    /// <summary>Checks the registrations a host needs before the first request (unused types are left lazy).</summary>
    internal static IReadOnlyList<Type> RequiredServices { get; } =
    [
        typeof(IndexRunStore), typeof(IndexPipeline), typeof(FileDistributedCache), typeof(UsageCounter),
        typeof(EntityExtractor), typeof(EntityResolver), typeof(ReportGenerator), typeof(IGraphStore), typeof(IVectorIndex),
    ];
}
