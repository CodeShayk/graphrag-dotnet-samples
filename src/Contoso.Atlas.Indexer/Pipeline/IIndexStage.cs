namespace Contoso.Atlas.Indexer.Pipeline;

public interface IIndexStage
{
    string Name { get; }        // "parse", "chunk", "extract", ...
    string Version { get; }     // e.g. StructureAwareChunker.Version or a prompt version
    Task RunAsync(IndexRunContext run, CancellationToken ct);
}

public interface IStageOutputStore
{
    Task<bool> HasAsync(string stage, string key, CancellationToken ct);
    Task<T?> GetAsync<T>(string stage, string key, CancellationToken ct);
    Task PutAsync<T>(string stage, string key, T value, CancellationToken ct);
    Task RemoveAsync(string stage, string key, CancellationToken ct);
}
