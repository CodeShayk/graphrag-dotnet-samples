using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Storage;

/// <summary>Atlas:Storage. Credentials and connection strings come from user-secrets or the environment, never files.</summary>
public sealed class StorageOptions
{
    public string Provider { get; set; } = "Neo4j";        // Neo4j or PostgreSql
    public int BatchSize { get; set; } = 1000;
    public Neo4jOptions Neo4j { get; set; } = new();
    public PostgreSqlOptions PostgreSql { get; set; } = new();
}

public sealed class Neo4jOptions
{
    public string Uri { get; set; } = "bolt://localhost:7687";
    public string Database { get; set; } = "neo4j";
    public string User { get; set; } = "";                 // secrets only
    public string Password { get; set; } = "";             // secrets only
}

public sealed class PostgreSqlOptions
{
    public string ConnectionString { get; set; } = "";     // secrets only

    /// <summary>Chapter 17: the read-only atlas_query role's connection string for generated queries (secrets only).</summary>
    public string QueryConnectionString { get; set; } = "";
}

/// <summary>Fails on first use of the options when the selected backend's credentials are missing, and says where they go.</summary>
public sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    public const string SecretsProject = "src/Contoso.Atlas.Indexer";

    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        if (options.BatchSize <= 0)
            return ValidateOptionsResult.Fail("Atlas:Storage:BatchSize must be a positive number of rows.");

        return options.Provider switch
        {
            "Neo4j" when options.Neo4j.User == "" || options.Neo4j.Password == "" => ValidateOptionsResult.Fail(
                "Atlas:Storage:Neo4j:User and Atlas:Storage:Neo4j:Password are missing. Set them with " +
                $"`dotnet user-secrets set \"Atlas:Storage:Neo4j:Password\" <password> --project {SecretsProject}` " +
                "(and the same for User), or with the environment variables Atlas__Storage__Neo4j__User and " +
                "Atlas__Storage__Neo4j__Password. Never put them in appsettings.json."),
            "PostgreSql" when options.PostgreSql.ConnectionString == "" => ValidateOptionsResult.Fail(
                "Atlas:Storage:PostgreSql:ConnectionString is missing. Set it with " +
                $"`dotnet user-secrets set \"Atlas:Storage:PostgreSql:ConnectionString\" \"Host=localhost;...\" --project {SecretsProject}` " +
                "or the environment variable Atlas__Storage__PostgreSql__ConnectionString. Never put it in appsettings.json."),
            _ => ValidateOptionsResult.Success,
        };
    }
}
