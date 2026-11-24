using System.Collections.Frozen;
using System.Globalization;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Labs.Chapter09;

/// <summary>Counts per label or table and the relationship weight sum (rounded to six decimals) after one load.</summary>
public sealed record LoadSnapshot(IReadOnlyList<(string Name, long Count)> Counts, double WeightSum)
{
    public static double Round(double weightSum) => Math.Round(weightSum, 6, MidpointRounding.AwayFromZero);

    /// <summary>True when every count and the rounded weight sum are identical.</summary>
    public bool Matches(LoadSnapshot other) =>
        Counts.SequenceEqual(other.Counts) && Round(WeightSum) == Round(other.WeightSum);

    public override string ToString() =>
        string.Join(", ", Counts.Select(c => $"{c.Name} {c.Count}")) +
        $"; sum(weight) {Round(WeightSum).ToString("F6", CultureInfo.InvariantCulture)}";
}

/// <summary>The load-twice lab's diagnostics on either store.</summary>
public interface IGraphCounts
{
    Task<LoadSnapshot> SnapshotAsync(CancellationToken cancellationToken);
    Task<string> ServerAsync(CancellationToken cancellationToken);
}

/// <summary>Neo4j: labels and relationship types are interpolated only after a whitelist check (Listing 9.16).</summary>
public sealed class GraphCounts(IDriver driver, IOptions<StorageOptions> options) : IGraphCounts
{
    private readonly StorageOptions _options = options.Value;

    private static readonly FrozenSet<string> Labels =
        new[] { "Document", "TextUnit", "Entity", "Community", "CommunityReport" }
            .ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> RelationshipTypes =
        new[] { "HAS_CHUNK", "MENTIONS", "RELATED", "IN_COMMUNITY", "PARENT_OF", "HAS_REPORT" }
            .ToFrozenSet(StringComparer.Ordinal);

    public async Task<long> CountNodesAsync(string label, CancellationToken cancellationToken)
    {
        if (!Labels.Contains(label))
            throw new ArgumentOutOfRangeException(nameof(label), label, "Not an Atlas node label.");

        cancellationToken.ThrowIfCancellationRequested();
        var result = await driver.ExecutableQuery($"MATCH (n:{label}) RETURN count(n) AS n")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync();
        return result.Result[0]["n"].As<long>();
    }

    public async Task<long> CountRelationshipsAsync(string type, CancellationToken cancellationToken)
    {
        if (!RelationshipTypes.Contains(type))
            throw new ArgumentOutOfRangeException(nameof(type), type, "Not an Atlas relationship type.");

        cancellationToken.ThrowIfCancellationRequested();
        var result = await driver.ExecutableQuery($"MATCH ()-[r:{type}]->() RETURN count(r) AS n")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync();
        return result.Result[0]["n"].As<long>();
    }

    public async Task<double> WeightSumAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await driver.ExecutableQuery("MATCH ()-[r:RELATED]->() RETURN coalesce(sum(r.weight), 0.0) AS w")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync();
        return result.Result[0]["w"].As<double>();
    }

    public async Task<LoadSnapshot> SnapshotAsync(CancellationToken cancellationToken)
    {
        var counts = new List<(string, long)>();
        foreach (var label in new[] { "Document", "TextUnit", "Entity" })
            counts.Add((label, await CountNodesAsync(label, cancellationToken)));
        foreach (var type in new[] { "HAS_CHUNK", "MENTIONS", "RELATED" })
            counts.Add((type, await CountRelationshipsAsync(type, cancellationToken)));
        return new LoadSnapshot(counts, await WeightSumAsync(cancellationToken));
    }

    public async Task<string> ServerAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await driver.ExecutableQuery(
                "CALL dbms.components() YIELD name, versions, edition RETURN name, versions[0] AS version, edition")
            .WithConfig(new QueryConfig(database: _options.Neo4j.Database))
            .ExecuteAsync();
        var r = result.Result[0];
        return $"{r["name"].As<string>()} {r["version"].As<string>()} {r["edition"].As<string>()}";
    }
}

/// <summary>PostgreSQL: table names are interpolated only after the same kind of whitelist check.</summary>
public sealed class PostgresGraphCounts(NpgsqlDataSource dataSource) : IGraphCounts
{
    private static readonly FrozenSet<string> Tables =
        new[] { "documents", "text_units", "entities", "mentions", "relationships",
                "communities", "community_members", "community_reports" }
            .ToFrozenSet(StringComparer.Ordinal);

    public async Task<long> CountRowsAsync(string table, CancellationToken cancellationToken)
    {
        if (!Tables.Contains(table))
            throw new ArgumentOutOfRangeException(nameof(table), table, "Not an Atlas table.");

        await using var cmd = dataSource.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<double> WeightSumAsync(CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("SELECT coalesce(sum(weight), 0)::double precision FROM relationships");
        return (double)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<LoadSnapshot> SnapshotAsync(CancellationToken cancellationToken)
    {
        var counts = new List<(string, long)>();
        foreach (var table in new[] { "documents", "text_units", "entities", "mentions", "relationships" })
            counts.Add((table, await CountRowsAsync(table, cancellationToken)));
        return new LoadSnapshot(counts, await WeightSumAsync(cancellationToken));
    }

    public async Task<string> ServerAsync(CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("SELECT 'PostgreSQL ' || current_setting('server_version')");
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}
