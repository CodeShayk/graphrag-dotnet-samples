using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Contoso.Atlas.Core.Search.Query;

public static class QueryServiceCollectionExtensions
{
    /// <summary>
    /// Chapter 17's operator tool: Atlas:Search:Query, text-to-sql@v1 and template-select@v1 on the answering client,
    /// the generated-query runner on a second, keyed ("query") NpgsqlDataSource built from
    /// Atlas:Storage:PostgreSql:QueryConnectionString, and the template runner on Neo4j. Needs AddAtlasLlm and
    /// AddAtlasGraphStore.
    /// </summary>
    public static IServiceCollection AddAtlasTextToQuery(this IServiceCollection services, IConfiguration config, string promptsDirectory)
    {
        services.AddOptions<QueryOptions>().Bind(config.GetSection("Atlas:Search:Query"))
            .Validate(o => o.TimeoutSeconds > 0 && o.MaxRows > 0, "Atlas:Search:Query needs a positive TimeoutSeconds and MaxRows.");
        services.TryAddKeyedSingleton("text-to-sql", (_, _) => QueryPrompt.Load(promptsDirectory, TextToSql.FileName));
        services.TryAddKeyedSingleton("template-select", (_, _) => QueryPrompt.Load(promptsDirectory, TemplateSelector.FileName));
        services.TryAddSingleton<TextToSql>();
        services.TryAddSingleton<TemplateSelector>();
        services.TryAddKeyedSingleton<NpgsqlDataSource>("query", (sp, _) =>
        {
            var cs = sp.GetRequiredService<IOptions<StorageOptions>>().Value.PostgreSql.QueryConnectionString;
            if (cs == "")
                throw new InvalidOperationException(
                    "Atlas:Storage:PostgreSql:QueryConnectionString is missing. Create the atlas_query role with " +
                    "src/Contoso.Atlas.Core/Storage/PostgreSql/query-role.sql, set its password, and store its connection string with " +
                    $"`dotnet user-secrets set \"Atlas:Storage:PostgreSql:QueryConnectionString\" \"Host=localhost;Username=atlas_query;...\" --project {StorageOptionsValidator.SecretsProject}`.");
            return NpgsqlDataSource.Create(cs);
        });
        services.TryAddSingleton<GeneratedQueryRunner>();
        services.TryAddSingleton<TemplateQueryRunner>();
        return services;
    }
}
