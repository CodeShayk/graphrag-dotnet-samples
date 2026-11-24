using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace Contoso.Atlas.Labs.Chapter09;

/// <summary>
/// The trap command (Neo4j only): empties the graph, drops the constraints (--no-constraints) or restores them (plain
/// trap), loads the entities, then loads the extracted relationships with Example 9.2's whole-pattern MERGE from two
/// concurrent writers, and counts the PaymentsGateway nodes.
/// </summary>
public static class TrapLab
{
    /// <summary>Example 9.2: the whole-pattern MERGE that duplicates nodes. Never use it outside this lab.</summary>
    public const string WholePatternMergeCypher =
        "MERGE (a:Entity {id: $sourceId})-[:RELATED {kind: ''}]->(b:Entity {id: $targetId})";

    public const string PaymentsGatewayId = "service:payments-gateway";

    public static async Task<int> RunAsync(IServiceProvider services, bool noConstraints, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        if (options.Provider != "Neo4j")
            throw new LabUsageException("trap shows Neo4j's whole-pattern MERGE; set Atlas__Storage__Provider=Neo4j to run it.");

        var driver = services.GetRequiredService<IDriver>();
        var store = services.GetRequiredService<IGraphStore>();
        var input = await LabGraph.LoadAsync(services.GetRequiredService<StructureAwareChunker>(), ct);
        var config = new QueryConfig(database: options.Neo4j.Database);

        await driver.VerifyConnectivityAsync();
        Console.WriteLine("Emptying the graph.");
        await driver.ExecutableQuery("MATCH (n) DETACH DELETE n").WithConfig(config).ExecuteAsync(ct);
        if (noConstraints)
        {
            Console.WriteLine("Dropping the uniqueness constraints.");
            foreach (var name in Neo4jGraphStore.ConstraintNames.Concat(["community_id", "community_report_id"]).Distinct())
                await driver.ExecutableQuery($"DROP CONSTRAINT {Whitelisted(name)} IF EXISTS").WithConfig(config).ExecuteAsync(ct);
        }
        else
        {
            Console.WriteLine("Restoring the uniqueness constraints.");
            await store.EnsureSchemaAsync(ct);
        }

        await store.UpsertEntitiesAsync(input.Graph.Entities, ct);
        var links = input.Graph.Relationships.Where(r => r.Kind == "").ToList();
        Console.WriteLine($"Loaded {input.Graph.Entities.Count} entities. Two writers now MERGE {links.Count} relationships with Example 9.2.");

        var writers = new[] { links, Enumerable.Reverse(links).ToList() }
            .Select(batch => WriteAsync(driver, config, batch, ct)).ToList();
        var errors = await Task.WhenAll(writers);
        for (int i = 0; i < errors.Length; i++)
            Console.WriteLine($"Writer {i + 1}: {errors[i] ?? "finished without an error"}");

        var count = await driver.ExecutableQuery("MATCH (e:Entity {id: $id}) RETURN count(e) AS n")
            .WithParameters(new { id = PaymentsGatewayId }).WithConfig(config).ExecuteAsync(ct);
        Console.WriteLine($"Entity nodes with id {PaymentsGatewayId}: {count.Result[0]["n"].As<long>()}");
        Console.WriteLine(noConstraints
            ? "Run plain `trap` next: it empties the graph and restores the constraints. Then reload with `load`."
            : "Reload the graph with `load` afterwards.");
        return 0;
    }

    private static async Task<string?> WriteAsync(IDriver driver, QueryConfig config, IReadOnlyList<GraphRelationship> links, CancellationToken ct)
    {
        foreach (var r in links)
        {
            try
            {
                await driver.ExecutableQuery(WholePatternMergeCypher)
                    .WithParameters(new { sourceId = r.SourceId, targetId = r.TargetId })
                    .WithConfig(config).ExecuteAsync(ct);
            }
            catch (ClientException ex)
            {
                return $"{ex.Code}: {ex.Message}";
            }
        }
        return null;
    }

    private static string Whitelisted(string name) =>
        name is "document_id" or "text_unit_id" or "entity_id" or "community_id" or "community_report_id"
            ? name
            : throw new ArgumentOutOfRangeException(nameof(name), name, "Not an Atlas constraint.");
}
