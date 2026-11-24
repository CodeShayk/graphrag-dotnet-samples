using System.Text.Json;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;
using Npgsql;

namespace Contoso.Atlas.Labs.Chapter09;

/// <summary>One row of Q1: a service within two hops of the vendor, its hop count, today's owner and lead, and sources.</summary>
public sealed record Q1Row(string Service, long Hops, string? Team, string? Lead, IReadOnlyList<string> Sources);

/// <summary>Compares two Q1 result sets row for row, with each source list compared as a set.</summary>
public static class Q1Diff
{
    /// <summary>The differences, one line each; empty when the two result sets match.</summary>
    public static IReadOnlyList<string> Compare(IReadOnlyList<Q1Row> left, IReadOnlyList<Q1Row> right, string leftName, string rightName)
    {
        static string Key(Q1Row r) => $"{r.Service} | hops {r.Hops} | team {r.Team ?? "—"} | lead {r.Lead ?? "—"}";
        static ILookup<string, SortedSet<string>> Index(IEnumerable<Q1Row> rows) =>
            rows.ToLookup(Key, r => new SortedSet<string>(r.Sources, StringComparer.Ordinal), StringComparer.Ordinal);

        var a = Index(left);
        var b = Index(right);
        var lines = new List<string>();
        foreach (var key in a.Select(g => g.Key).Union(b.Select(g => g.Key)).Order(StringComparer.Ordinal))
        {
            var fromA = a[key].ToList();
            var fromB = b[key].ToList();
            if (fromA.Count == 0) { lines.Add($"only in {rightName}: {key}"); continue; }
            if (fromB.Count == 0) { lines.Add($"only in {leftName}: {key}"); continue; }
            if (fromA.Count != fromB.Count) { lines.Add($"{key}: {fromA.Count} rows in {leftName}, {fromB.Count} in {rightName}"); continue; }
            var unmatched = fromA.Where(s => !fromB.Any(t => t.SetEquals(s))).ToList();
            foreach (var sources in unmatched)
            {
                var other = fromB.FirstOrDefault(t => !fromA.Any(s => s.SetEquals(t))) ?? [];
                lines.Add($"{key}: sources differ ({leftName} only: {string.Join(", ", sources.Except(other))}; " +
                          $"{rightName} only: {string.Join(", ", other.Except(sources))})");
            }
        }
        return lines;
    }
}

/// <summary>The q1 command: runs Queries/q1.cypher or Queries/q1.sql with the vendor id as a parameter.</summary>
public static class Q1Lab
{
    public const string DefaultVendor = "vendor:fabrikam-payments";

    public static string QueryPath(string fileName) => Path.Combine(LabPaths.LabDirectory, "Queries", fileName);

    public static string CapturePath(string provider) =>
        Path.Combine(LabPaths.CapturesDirectory, $"q1-{provider.ToLowerInvariant()}.json");

    public static async Task<int> RunAsync(IServiceProvider services, string vendorId, CancellationToken ct)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var rows = options.Provider == "Neo4j"
            ? await RunNeo4jAsync(services.GetRequiredService<IDriver>(), options, vendorId)
            : await RunPostgresAsync(services.GetRequiredService<NpgsqlDataSource>(), vendorId, ct);

        Console.WriteLine($"Q1 on {options.Provider}: services within two hops of {vendorId}, with today's owners and sources");
        Console.WriteLine($"{"Service",-20} {"Hops",4}  {"Owner team",-22} {"Tech lead",-18} Sources");
        foreach (var r in rows)
            Console.WriteLine($"{r.Service,-20} {r.Hops,4}  {r.Team ?? "—",-22} {r.Lead ?? "—",-18} {string.Join(", ", r.Sources)}");
        if (rows.Count == 0)
            Console.WriteLine($"(no rows: is {vendorId} loaded? Run `load` first.)");
        foreach (var service in rows.GroupBy(r => r.Service).Where(g => g.Count() > 1))
            Console.WriteLine($"Note: {service.Key} has {service.Count()} rows, so more than one open OWNS or LEADS interval. " +
                              "Report it as a gap before anyone pages from it.");

        var path = CapturePath(options.Provider);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { provider = options.Provider, vendorId, rows }, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");

        var otherProvider = options.Provider == "Neo4j" ? "PostgreSql" : "Neo4j";
        var otherPath = CapturePath(otherProvider);
        if (File.Exists(otherPath))
        {
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(otherPath, ct));
            if (json.RootElement.GetProperty("vendorId").GetString() == vendorId)
            {
                var other = json.RootElement.GetProperty("rows").Deserialize<List<Q1Row>>(LabCorpus.Json) ?? [];
                var diff = Q1Diff.Compare(rows, other, options.Provider, otherProvider);
                Console.WriteLine();
                Console.WriteLine(diff.Count == 0
                    ? $"Matches the last {otherProvider} run row for row (sources compared as sets)."
                    : $"Differs from the last {otherProvider} run:\n  " + string.Join("\n  ", diff));
            }
        }
        return 0;
    }

    private static async Task<IReadOnlyList<Q1Row>> RunNeo4jAsync(IDriver driver, StorageOptions options, string vendorId)
    {
        var cypher = await File.ReadAllTextAsync(QueryPath("q1.cypher"));
        var result = await driver.ExecutableQuery(cypher)
            .WithParameters(new { vendorId })
            .WithConfig(new QueryConfig(database: options.Neo4j.Database))
            .ExecuteAsync();
        return [.. result.Result.Select(r => new Q1Row(
            r["service"].As<string>(), r["hops"].As<long>(), r["team"] as string, r["lead"] as string,
            r["sources"].As<List<string>>()))];
    }

    private static async Task<IReadOnlyList<Q1Row>> RunPostgresAsync(NpgsqlDataSource dataSource, string vendorId, CancellationToken ct)
    {
        var sql = await File.ReadAllTextAsync(QueryPath("q1.sql"), ct);
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("vendorId", vendorId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Q1Row>();
        while (await reader.ReadAsync(ct))
            rows.Add(new Q1Row(reader.GetString(0), Convert.ToInt64(reader.GetValue(1)),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetFieldValue<string[]>(4)));
        return rows;
    }
}
