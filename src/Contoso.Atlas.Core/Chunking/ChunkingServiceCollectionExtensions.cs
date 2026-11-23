using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.ML.Tokenizers;

namespace Contoso.Atlas.Core.Chunking;

public static class ChunkingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the o200k tokenizer (Chapter 2's TiktokenTokenizer.CreateForModel("gpt-4o"), unless one is already
    /// registered), TokenCounter and StructureAwareChunker as singletons. AtlasOptions must be bound by the caller.
    /// </summary>
    public static IServiceCollection AddAtlasChunking(this IServiceCollection services)
    {
        services.TryAddSingleton<Tokenizer>(_ => TiktokenTokenizer.CreateForModel("gpt-4o"));
        services.TryAddSingleton<TokenCounter>();
        services.TryAddSingleton<StructureAwareChunker>();
        return services;
    }
}
