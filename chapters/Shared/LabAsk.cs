using System.Reflection;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs;

/// <summary>
/// Chapter 17 on: the host the answering labs share. It registers the LLM clients, the graph store, the embeddings and
/// the ask pipeline (router, hybrid legs, the four modes and the citation gate) exactly as the API does, with prompts
/// and the alias table from the repository and the baseline corpus from Atlas:Baseline:CorpusPath.
/// </summary>
public static class LabAsk
{
    public static HostApplicationBuilder CreateBuilder()
    {
        var builder = Host.CreateApplicationBuilder([]);
        builder.Configuration.AddUserSecrets(Assembly.GetEntryAssembly()!, optional: true);   // the Indexer's secrets id
        builder.Services.AddAtlasLlm(builder.Configuration);
        builder.Services.ResolveIndexingPathsAgainstRepository();
        builder.Services.AddAtlasGraphStore(builder.Configuration);
        builder.Services.AddAtlasEmbeddings(builder.Configuration);
        builder.Services.AddAtlasAsk(builder.Configuration, LabPaths.PromptsDirectory,
            LabPaths.Resolve(builder.Configuration["Atlas:Search:AliasFile"] ?? Path.Combine(LabPaths.DefaultCorpus, "aliases.json")),
            LabPaths.Resolve(builder.Configuration["Atlas:Baseline:CorpusPath"] ?? LabPaths.DefaultCorpus));
        return builder;
    }

    /// <summary>Builds the host, validates options at startup, and runs <paramref name="body"/> with clear messages for the usual failures.</summary>
    public static async Task<int> RunAsync(HostApplicationBuilder builder, Func<IServiceProvider, CancellationToken, Task<int>> body)
    {
        IHost host;
        try
        {
            host = builder.Build();
            host.Services.GetService<IStartupValidator>()?.Validate();
        }
        catch (Exception ex) when (ex is InvalidOperationException or OptionsValidationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        using (host)
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var storage = host.Services.GetRequiredService<IOptions<StorageOptions>>();
            try
            {
                return await body(host.Services, cts.Token);
            }
            catch (LabUsageException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            catch (OptionsValidationException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine("Set Atlas__Llm__<key>__Digest for extraction, answering and judge (Chapter 3), " +
                                        "Atlas__Embedding__Digest (Chapter 10) and the storage secrets from Chapter 9.");
                return 2;
            }
            catch (Exception ex) when (LabStorage.Explain(ex, storage.Value) is { } message)
            {
                Console.Error.WriteLine(message);
                return 2;
            }
            catch (HttpRequestException ex)
            {
                Console.Error.WriteLine($"Ollama isn't reachable or refused the call ({ex.Message}). Start it with `ollama serve`.");
                return 2;
            }
        }
    }

    /// <summary>Fails fast unless Ollama serves the answering model and the embedding model with the pinned digest; returns the Ollama version.</summary>
    public static async Task<string> EnsureOllamaAsync(IServiceProvider services, CancellationToken ct, string key = "answering")
    {
        var atlas = services.GetRequiredService<IOptions<AtlasOptions>>().Value;
        var embedding = services.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
        var model = services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get(key);   // validates
        using var server = new OllamaServer(atlas.Ollama.Endpoint);
        var version = await server.EnsureReachableAsync(ct);
        await server.EnsureModelInstalledAsync(model.Model, ct);
        try
        {
            EmbeddingDigestCheck.EnsureMatches(OllamaServer.Short(await server.GetDigestAsync(embedding.Model, ct)), embedding);
        }
        catch (InvalidOperationException ex)
        {
            throw new LabUsageException(ex.Message);
        }
        return version;
    }

    /// <summary>One question through the ask service in its own scope (DRIFT's trace is per question).</summary>
    public static async Task<AskResponse> AskAsync(IServiceProvider services, string question, Core.Search.AccessScope scope,
        string? mode, CancellationToken ct)
    {
        await using var questionScope = services.CreateAsyncScope();
        return await questionScope.ServiceProvider.GetRequiredService<AskService>().AnswerAsync(new AskRequest(question), scope, mode, ct);
    }
}
