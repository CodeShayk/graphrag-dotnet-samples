using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Hybrid;
using Contoso.Atlas.Core.Search.Query;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter17;

/// <summary>Table 17.1: the expected route for each signature question (a design choice, checked by the lab).</summary>
public static class Table17_1
{
    public sealed record Expected(string Mode, string? Rule);

    public static IReadOnlyDictionary<string, Expected> Rows { get; } = new Dictionary<string, Expected>
    {
        ["Q1"] = new("local", "dependency cue"),
        ["Q2"] = new("global", "global cue"),
        ["Q3"] = new("local", "alias match"),
        ["Q4"] = new("local", "temporal cue"),
        ["Q5"] = new("local", null),     // classifier decides
        ["Q6"] = new("local", null),     // classifier decides
        ["Q7"] = new("drift", "change cue"),
    };

    /// <summary>"match" when the mode agrees and, where a rule should fire, the same rule fired.</summary>
    public static string Compare(string id, RouteDecision route) =>
        !Rows.TryGetValue(id, out var e) ? "-"
        : route.Mode != e.Mode ? $"MISMATCH (expected {e.Mode})"
        : e.Rule is not null && (route.DecidedBy != "rule" || route.Reason != e.Rule) ? $"mode matches, expected rule '{e.Rule}'"
        : "match";
}

/// <summary>The fulltext, route, keyword, ask and query commands.</summary>
public static class RouteLab
{
    public static async Task<int> FullTextAsync(IServiceProvider services, CancellationToken ct)
    {
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        await services.GetRequiredService<IGraphStore>().EnsureSchemaAsync(ct);   // the full-text step runs with the schema
        Console.WriteLine(storage.Provider == "Neo4j"
            ? "Neo4j: CREATE FULLTEXT INDEX text_unit_text IF NOT EXISTS FOR (t:TextUnit) ON EACH [t.text] (Listing 17.1)."
            : "PostgreSQL: text_units.search tsvector (generated, english) and the GIN index text_units_search (Listing 17.3).");
        Console.WriteLine("Check the analyzer: query a neighbouring identifier (keyword --query \"ADR-0050\"), and on PostgreSQL run " +
                          "SELECT * FROM ts_debug('english', 'ADR-0051').");
        return 0;
    }

    public static async Task<int> RouteAsync(IServiceProvider services, IReadOnlyList<(string Id, string Question)> questions, CancellationToken ct)
    {
        var router = services.GetRequiredService<QuestionRouter>();
        var rules = services.GetRequiredService<RuleRouter>();
        if (questions.Any(q => rules.TryRoute(q.Question) is null)) await LabAsk.EnsureOllamaAsync(services, ct);   // the classifier
        Console.WriteLine("Q    mode    type        decided by  reason / Table 17.1");
        var rows = new List<object>();
        foreach (var (id, question) in questions)
        {
            var route = await router.ChooseAsync(question, null, ct);
            var check = Table17_1.Compare(id, route);
            Console.WriteLine($"{id,-4} {route.Mode,-7} {route.Type?.ToString() ?? "-",-11} {route.DecidedBy,-11} {route.Reason}" +
                              $"{(route.PinIdentifiers ? " [identifiers pinned]" : "")} · {check}");
            rows.Add(new { id, question, route, check });
        }
        Console.WriteLine("Seven questions are a sanity check of the rules, not a measure of routing accuracy. " +
                          "Run Q5 and Q6 three times: a classifier can change its mind.");
        await WriteCaptureAsync("route.json", rows, ct);
        return 0;
    }

    public static async Task<int> KeywordAsync(IServiceProvider services, string query, CancellationToken ct)
    {
        var store = services.GetRequiredService<IGraphStore>();
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var hybrid = services.GetRequiredService<IOptions<HybridSearchOptions>>().Value;
        Console.WriteLine($"Identifiers: {string.Join(", ", KeywordQuery.Identifiers(query))}; terms: {string.Join(", ", KeywordQuery.Terms(query))}");
        Console.WriteLine(storage.Provider == "Neo4j"
            ? $"Lucene query: {KeywordQuery.ForLucene(query)}"
            : $"websearch_to_tsquery: {KeywordQuery.ForWebSearch(query)} · identifiers: {KeywordQuery.IdentifiersForWebSearch(query)}");
        var hits = await store.SearchTextUnitsAsync(query, [.. AccessScope.Operator.Groups], hybrid.CandidatesPerLeg, ct);
        var units = (await store.GetTextUnitsAsync([.. hits.Select(h => h.TextUnitId)], ct)).ToDictionary(u => u.Id, StringComparer.Ordinal);
        if (hits.Count == 0) Console.WriteLine("No text unit matches: no indexed document mentions these words in the operator scope.");
        for (int i = 0; i < hits.Count; i++)
        {
            var u = units.GetValueOrDefault(hits[i].TextUnitId);
            Console.WriteLine($"{i + 1,3}. {hits[i].TextUnitId} {hits[i].Score,8:F3} {u?.DocumentId ?? "?"} · {string.Join("; ", u?.SectionPaths ?? [])}" +
                              $"{(u is not null && KeywordQuery.Identifiers(query).Any(id => Core.Search.Quality.Anchors.ContainsWord(u.Text, id)) ? " (names the identifier)" : "")}");
        }
        await WriteCaptureAsync($"keyword-{Slug(query)}.json", new { query, provider = storage.Provider, hits }, ct);
        return 0;
    }

    public static async Task<int> AskAsync(IServiceProvider services, string questionArg, CancellationToken ct)
    {
        var version = await LabAsk.EnsureOllamaAsync(services, ct);
        var (id, question) = LabQuestions.Resolve(questionArg);
        Console.WriteLine($"{Environment.MachineName} · Ollama {version} · operator scope · {DateTimeOffset.Now:yyyy-MM-dd}");
        Console.WriteLine($"{id}: {question}");
        var response = await LabAsk.AskAsync(services, question, AccessScope.Operator, null, ct);
        Print(response);
        await WriteCaptureAsync($"ask-{(id == "free" ? Slug(question) : id.ToLowerInvariant())}.json", new { id, question, response, evidence = Evidence(response) }, ct);
        return 0;
    }

    public static void Print(AskResponse r)
    {
        Console.WriteLine($"Route: {r.Route.Mode} ({r.Route.DecidedBy}: {r.Route.Reason}){(r.Route.PinIdentifiers ? ", identifiers pinned" : "")}");
        if (r.Evidence?.Fusion is { } fusion)
        {
            Console.WriteLine($"Fusion: identifiers [{string.Join(", ", fusion.Identifiers)}], pinned [{string.Join(", ", fusion.Pinned)}]");
            foreach (var f in fusion.Fused.Take(10))
                Console.WriteLine($"  {f.TextUnitId} {f.Score:F4} {string.Join(" ", f.Ranks.Select(p => $"{p.Key}:{p.Value}"))}");
        }
        Console.WriteLine();
        Console.WriteLine(r.Answer);
        Console.WriteLine();
        Console.WriteLine("Sources: " + (r.Citations.Count == 0 ? "none" : string.Join("; ", r.Citations.Select(c => $"[{c.Handle}] {c}"))));
        Console.WriteLine($"Seeds: {(r.Seeds.Count == 0 ? "none" : string.Join(", ", r.Seeds))}");
        Console.WriteLine($"Searched documents: {(r.SearchedDocuments.Count == 0 ? "none" : string.Join(", ", r.SearchedDocuments))}");
        Console.WriteLine($"Gate: {r.Gate}{(r.Refused ? " · refused" : "")}{(r.Declined ? " · declined" : "")}");
    }

    public static async Task<int> QueryAsync(IServiceProvider services, string question, CancellationToken ct)
    {
        await LabAsk.EnsureOllamaAsync(services, ct);
        var storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        Console.WriteLine("Text-to-query is an operator tool: this lab runs it as an operator holding both groups.");
        QueryResult result;
        if (storage.Provider == "PostgreSql")
        {
            var generated = await services.GetRequiredService<TextToSql>().GenerateAsync(question, ct);
            if (generated is null) { Console.WriteLine("The model returned an empty query: the schema can't answer the question."); return 0; }
            Console.WriteLine($"SQL: {generated.Sql}");
            Console.WriteLine($"Parameters: {string.Join(", ", generated.Parameters.Select(p => $"@{p.Key}={p.Value}"))}");
            result = await services.GetRequiredService<GeneratedQueryRunner>().RunAsync(generated, ct);
        }
        else
        {
            var selection = await services.GetRequiredService<TemplateSelector>().SelectAsync(question, ct);
            if (selection is null) { Console.WriteLine("The model chose no template."); return 0; }
            Console.WriteLine(JsonSerializer.Serialize(selection));
            result = await services.GetRequiredService<TemplateQueryRunner>().RunAsync(selection, ct);
        }
        if (!result.Ok) { Console.WriteLine($"Rejected: {result.Rejected}"); return 1; }
        foreach (var row in result.Rows)
            Console.WriteLine(string.Join(" | ", row.Select(v => v switch { null => "null", string[] a => string.Join(",", a), System.Collections.IEnumerable e and not string => string.Join(",", e.Cast<object>()), _ => v.ToString() })));
        Console.WriteLine($"{result.Rows.Count} rows{(result.Truncated ? " (truncated at Atlas:Search:Query:MaxRows; the count isn't complete)" : "")}");
        return 0;
    }

    public static object? Evidence(AskResponse r) => r.Evidence is not { } e ? null
        : new { e.Mode, e.RankedDocuments, e.Supplied, fusion = e.Fusion };

    private static async Task WriteCaptureAsync(string name, object value, CancellationToken ct)
    {
        var path = Path.Combine(LabPaths.CapturesDirectory, name);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, LabCorpus.Json), ct);
        Console.WriteLine($"Wrote {Path.GetRelativePath(LabPaths.RepositoryRoot, path)}");
    }

    public static string Slug(string text) =>
        new string([.. text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')]).Trim('-') is var s && s.Length > 40 ? s[..40] : s;
}
