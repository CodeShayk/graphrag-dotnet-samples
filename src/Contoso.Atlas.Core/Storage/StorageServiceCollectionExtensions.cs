using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Core.Storage;

public static class StorageServiceCollectionExtensions
{
    public static IServiceCollection AddAtlasGraphStore(
        this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Atlas:Storage");
        services.Configure<StorageOptions>(section);
        services.AddSingleton<IValidateOptions<StorageOptions>, StorageOptionsValidator>();   // missing secrets fail clearly

        switch (section["Provider"] ?? "Neo4j")
        {
            case "Neo4j":
                services.AddSingleton<IDriver>(sp =>
                {
                    var o = sp.GetRequiredService<IOptions<StorageOptions>>().Value.Neo4j;
                    return GraphDatabase.Driver(o.Uri, AuthTokens.Basic(o.User, o.Password));
                });
                services.AddSingleton<IGraphStore, Neo4j.Neo4jGraphStore>();
                break;
            case "PostgreSql":
                services.AddSingleton(sp => NpgsqlDataSource.Create(
                    sp.GetRequiredService<IOptions<StorageOptions>>().Value.PostgreSql.ConnectionString));
                services.AddSingleton<IGraphStore, PostgreSql.PostgresGraphStore>();
                break;
            case var other:
                throw new InvalidOperationException(
                    $"Atlas:Storage:Provider must be Neo4j or PostgreSql, not '{other}'.");
        }
        return services;
    }
}
