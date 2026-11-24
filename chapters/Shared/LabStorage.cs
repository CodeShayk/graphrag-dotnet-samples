using System.Net.Sockets;
using Contoso.Atlas.Core.Storage;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Labs;

/// <summary>Turns "the database isn't there" into a clear message for the labs that need Neo4j or PostgreSQL (Chapters 9–12).</summary>
public static class LabStorage
{
    public static string Provider(StorageOptions options) => options.Provider;

    /// <summary>A message for a connection or authentication failure, or null when the exception is something else.</summary>
    public static string? Explain(Exception ex, StorageOptions options) => ex switch
    {
        AuthenticationException => $"Neo4j at {options.Neo4j.Uri} refused the credentials. Check Atlas:Storage:Neo4j:User " +
                                   "and :Password in user-secrets (dotnet user-secrets list --project src/Contoso.Atlas.Indexer).",
        ServiceUnavailableException or SecurityException =>
            $"Neo4j isn't reachable at {options.Neo4j.Uri} ({ex.Message}). Start the atlas-neo4j container (Chapter 9, " +
            "Listing 9.3), or set Atlas__Storage__Provider=PostgreSql to use PostgreSQL.",
        PostgresException { SqlState: "28P01" or "28000" } =>
            "PostgreSQL refused the credentials in Atlas:Storage:PostgreSql:ConnectionString (user-secrets on src/Contoso.Atlas.Indexer).",
        NpgsqlException { InnerException: SocketException or TimeoutException } or NpgsqlException { IsTransient: true } =>
            $"PostgreSQL isn't reachable ({ex.Message}). Start the atlas-postgres container (Chapter 9, Listing 9.7), " +
            "or set Atlas__Storage__Provider=Neo4j to use Neo4j.",
        _ => null,
    };
}
