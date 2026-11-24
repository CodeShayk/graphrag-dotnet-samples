using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Tests.Storage;

/// <summary>Removes what the live tests wrote: entities, communities and reports whose ids start with "test".</summary>
internal static class LiveCleanup
{
    public static async Task RemoveTestEntitiesAsync(IServiceProvider services, string provider, CancellationToken ct)
    {
        if (provider == "Neo4j")
        {
            var database = services.GetRequiredService<IOptions<StorageOptions>>().Value.Neo4j.Database;
            var driver = services.GetRequiredService<IDriver>();
            foreach (var cypher in new[]
                     {
                         "MATCH (e:Entity) WHERE e.id STARTS WITH 'test:' DETACH DELETE e",
                         "MATCH (c:Community) WHERE c.id STARTS WITH 'test' DETACH DELETE c",
                         "MATCH (r:CommunityReport) WHERE r.id STARTS WITH 'test' DETACH DELETE r",
                     })
                await driver.ExecutableQuery(cypher).WithConfig(new QueryConfig(database: database)).ExecuteAsync(ct);
            return;
        }

        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var cmd = dataSource.CreateCommand("""
            DELETE FROM relationships WHERE source_id LIKE 'test:%' OR target_id LIKE 'test:%';
            DELETE FROM mentions WHERE entity_id LIKE 'test:%';
            DELETE FROM entities WHERE id LIKE 'test:%';
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
