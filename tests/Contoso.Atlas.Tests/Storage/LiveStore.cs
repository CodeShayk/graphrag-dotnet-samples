using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Tests.Storage;

/// <summary>
/// Builds a service provider against a running Neo4j or PostgreSQL, configured like the labs (the Indexer's
/// user-secrets id, then Atlas__… environment variables). Tests that use it carry Category=RequiresNeo4j or
/// RequiresPostgres and skip when the credentials are missing or the server doesn't answer.
/// </summary>
internal static class LiveStore
{
    public static async Task<ServiceProvider> ConnectAsync(string provider, CancellationToken ct)
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets("contoso-atlas-indexer")
            .AddEnvironmentVariables()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Atlas:Storage:Provider"] = provider })
            .Build();
        var services = new ServiceCollection().AddAtlasGraphStore(configuration).BuildServiceProvider();
        try
        {
            _ = services.GetRequiredService<IOptions<StorageOptions>>().Value;
            await services.GetRequiredService<IGraphStore>().EnsureSchemaAsync(ct);
            return services;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await services.DisposeAsync();
            Assert.Skip($"{provider} isn't configured or reachable: {ex.Message}");
            throw;   // unreachable: Assert.Skip throws
        }
    }
}
