using System.Globalization;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>The prompts folder a run reads its prompt versions from.</summary>
public sealed record PromptsDirectory(string Path);

/// <summary>
/// The current configuration as a run record holds it: models and digests from Atlas:Llm:extraction and
/// Atlas:Embedding, the Ollama version from GET /api/version, prompt versions from each prompt file's first line,
/// package versions from the loaded assemblies, the store's server version (and GDS on Neo4j), and every
/// output-shaping setting under its configuration name.
/// </summary>
public sealed class LiveRunConfigurationSource(
    IOptionsMonitor<LlmClientSettings> llm, IOptions<EmbeddingOptions> embedding, IOptions<AtlasOptions> atlas,
    IOptions<ExtractionOptions> extraction, IOptions<ResolutionOptions> resolution, IOptions<ClusteringOptions> clustering,
    IOptions<IndexingOptions> indexing, IOptions<StorageOptions> storage, IHttpClientFactory http,
    IServiceProvider services, PromptsDirectory prompts) : IRunConfigurationSource
{
    public async Task<RunConfiguration> CurrentAsync(CancellationToken ct)
    {
        var chat = llm.Get("extraction");
        var (store, gds) = await StoreVersionAsync(ct);
        var versions = new RunVersions(chat.Model, chat.Digest, embedding.Value.Model, embedding.Value.Digest,
            await OllamaVersionAsync(ct), DocumentBuilder.NormalizerVersion, StructureAwareChunker.Version,
            PromptVersions(prompts.Path), Packages(), store, gds);
        return new RunConfiguration(versions, Settings(atlas.Value, extraction.Value, resolution.Value, clustering.Value,
            chat, embedding.Value, indexing.Value, storage.Value));
    }

    public static IReadOnlyDictionary<string, string> Settings(AtlasOptions atlas, ExtractionOptions extraction,
        ResolutionOptions resolution, ClusteringOptions clustering, LlmClientSettings chat, EmbeddingOptions embedding,
        IndexingOptions indexing, StorageOptions storage)
    {
        static string N(double d) => d.ToString("R", CultureInfo.InvariantCulture);
        static string I(int i) => i.ToString(CultureInfo.InvariantCulture);
        return new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Atlas:Chunking:Size"] = I(atlas.Chunking.Size),
            ["Atlas:Chunking:Overlap"] = I(atlas.Chunking.Overlap),
            ["Atlas:Chunking:StripHiddenBlocks"] = atlas.Chunking.StripHiddenBlocks ? "true" : "false",   // Chapter 20
            ["Atlas:Extraction:Gleanings"] = I(extraction.Gleanings),
            ["Atlas:Resolution:High"] = N(resolution.High),
            ["Atlas:Resolution:Low"] = N(resolution.Low),
            ["Atlas:Resolution:HomonymCutoff"] = N(resolution.HomonymCutoff),
            ["Atlas:Resolution:NearestNeighbours"] = I(resolution.NearestNeighbours),
            ["Atlas:Clustering:MaxClusterSize"] = I(clustering.MaxClusterSize),
            ["Atlas:Clustering:Seed"] = I(clustering.Seed),
            ["Atlas:Clustering:Resolution"] = N(clustering.Resolution),
            ["Atlas:Clustering:Theta"] = N(clustering.Theta),
            ["Atlas:Clustering:ExcludedEntityIds"] = string.Join(",", clustering.ExcludedEntityIds.Order(StringComparer.Ordinal)),
            ["Atlas:Clustering:DownWeightedEntityIds"] = string.Join(",", clustering.DownWeightedEntityIds.Order(StringComparer.Ordinal)),
            ["Atlas:Clustering:DownWeightFactor"] = N(clustering.DownWeightFactor),
            ["Atlas:Llm:extraction:NumCtx"] = I(chat.NumCtx),
            ["Atlas:Llm:extraction:Temperature"] = N(chat.Temperature),
            ["Atlas:Llm:extraction:Seed"] = chat.Seed.ToString(CultureInfo.InvariantCulture),
            ["Atlas:Embedding:MaxInputTokens"] = I(embedding.MaxInputTokens),
            ["Atlas:Storage:Provider"] = storage.Provider,
            ["Atlas:Indexing:MaxDegreeOfParallelism"] = I(indexing.MaxDegreeOfParallelism),   // informational
        };
    }

    /// <summary>Each prompt file's version from its first line ("prompt: extraction@v1"), keyed by its name.</summary>
    public static IReadOnlyDictionary<string, string> PromptVersions(string directory)
    {
        var versions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(directory)) return versions;
        foreach (var file in Directory.EnumerateFiles(directory, "*@v*.txt"))
        {
            var fileName = Path.GetFileNameWithoutExtension(file);
            var first = File.ReadLines(file).FirstOrDefault() ?? "";
            var version = first.StartsWith("prompt:", StringComparison.Ordinal) ? first["prompt:".Length..].Trim() : fileName;
            var name = version[..version.IndexOf('@', StringComparison.Ordinal)];
            // the highest version of each prompt wins when several are present
            if (!versions.TryGetValue(name, out var existing) || string.CompareOrdinal(existing, version) < 0)
                versions[name] = version;
        }
        return versions;
    }

    private static IReadOnlyDictionary<string, string> Packages() =>
        new[] { typeof(IChatClient), typeof(OllamaSharp.OllamaApiClient), typeof(IDriver), typeof(NpgsqlDataSource),
                typeof(Microsoft.ML.Tokenizers.Tokenizer), typeof(Contoso.Atlas.Core.Storage.IGraphStore) }
            .Select(t => t.Assembly)
            .DistinctBy(a => a.GetName().Name)
            .ToDictionary(a => a.GetName().Name ?? "?",
                a => a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
                     ?? a.GetName().Version?.ToString() ?? "?", StringComparer.Ordinal);

    private async Task<string> OllamaVersionAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var reply = await http.CreateClient("ollama").GetFromJsonAsync<VersionReply>("/api/version", timeout.Token);
            return reply?.Version ?? "unknown";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return "unreachable";
        }
    }

    private async Task<(string Store, string? Gds)> StoreVersionAsync(CancellationToken ct)
    {
        var o = storage.Value;
        try
        {
            if (o.Provider == "Neo4j")
            {
                var driver = services.GetRequiredService<IDriver>();
                var config = new QueryConfig(database: o.Neo4j.Database);
                var server = await driver.ExecutableQuery(
                        "CALL dbms.components() YIELD name, versions, edition RETURN name + ' ' + versions[0] + ' ' + edition AS v")
                    .WithConfig(config).ExecuteAsync(ct);
                string? gds = null;
                try
                {
                    var g = await driver.ExecutableQuery("RETURN gds.version() AS v").WithConfig(config).ExecuteAsync(ct);
                    gds = g.Result[0]["v"].As<string>();
                }
                catch (ClientException)
                {
                    gds = null;                                    // GDS isn't installed
                }
                return (server.Result[0]["v"].As<string>(), gds);
            }
            var source = services.GetRequiredService<NpgsqlDataSource>();
            await using var version = source.CreateCommand("SHOW server_version");
            var postgres = (string?)await version.ExecuteScalarAsync(ct) ?? "?";
            await using var vector = source.CreateCommand("SELECT extversion FROM pg_extension WHERE extname = 'vector'");
            var pgvector = (string?)await vector.ExecuteScalarAsync(ct);
            return ($"PostgreSQL {postgres}" + (pgvector is null ? "" : $" · pgvector {pgvector}"), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OptionsValidationException)
        {
            return ($"{o.Provider} (unreachable: {ex.GetType().Name})", null);
        }
    }

    private sealed record VersionReply([property: JsonPropertyName("version")] string? Version);
}
