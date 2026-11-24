using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Contoso.Atlas.Core.Search.Query;

/// <summary>Atlas:Search:Query: the client-side command timeout (seconds) and the row cap for generated queries.</summary>
public sealed class QueryOptions
{
    public int TimeoutSeconds { get; set; } = 5;
    public int MaxRows { get; set; } = 200;
}

public sealed record GeneratedQuery(string Sql, Dictionary<string, string> Parameters);
public sealed record QueryResult(bool Ok, string? Rejected, IReadOnlyList<object?[]> Rows, bool Truncated);

/// <summary>
/// Listing 17.9: a generated query runs only after <see cref="QueryGuard"/> passes it, on the read-only atlas_query
/// role's data source (keyed "query"), with a client-side timeout and a row cap. It reads one row past MaxRows to mark
/// the result truncated. Parameters arrive as strings, which is why text-to-sql@v1 asks for casts.
/// </summary>
public sealed class GeneratedQueryRunner(
    [FromKeyedServices("query")] NpgsqlDataSource readOnly, IOptions<QueryOptions> options)
{
    public async Task<QueryResult> RunAsync(GeneratedQuery q, CancellationToken ct)
    {
        if (!QueryGuard.IsAllowed(q.Sql, out var reason))      // whitelisted tables, SELECT only
            return new(false, reason, [], false);

        await using var conn = await readOnly.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(q.Sql, conn)
            { CommandTimeout = options.Value.TimeoutSeconds };
        foreach (var (name, value) in q.Parameters)
            cmd.Parameters.AddWithValue(name, value);

        var max = options.Value.MaxRows;
        var rows = new List<object?[]>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (rows.Count <= max && await reader.ReadAsync(ct))
        {
            var row = new object?[reader.FieldCount];
            reader.GetValues(row!);                                   // the listing omits "!": GetValues takes object[]
            rows.Add(row);
        }
        return new(true, null, rows.Take(max).ToList(), rows.Count > max);
    }
}
