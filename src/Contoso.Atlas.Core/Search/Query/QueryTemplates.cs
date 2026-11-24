using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Neo4j.Driver;

namespace Contoso.Atlas.Core.Search.Query;

/// <summary>
/// Example 17.1's shape: a template id and its parameter values. The model returns a <see cref="TemplateSelectionDraft"/>
/// (parameters as a list of name and value), which <see cref="TemplateSelector"/> turns into this record.
/// </summary>
public sealed record TemplateSelection(string Template, Dictionary<string, string> Parameters);

/// <summary>One fixed, parameterized read query. The row limit is appended in code, never by the model.</summary>
public sealed record QueryTemplate(string Id, string Description, IReadOnlyList<string> Parameters, string Cypher);

/// <summary>
/// Section 17.4's Neo4j alternative to generated Cypher: a fixed registry of Chapter 9's parameterized queries. An
/// unknown template id, an unknown or missing parameter name or an entity id outside the type:kebab-name form is
/// rejected; values are bound as parameters and the row limit is appended here.
/// </summary>
public static partial class QueryTemplates
{
    public static IReadOnlyDictionary<string, QueryTemplate> All { get; } = new[]
    {
        // Listing 9.12's two-hop dependency query, with the start entity as a parameter.
        new QueryTemplate("dependents-within-two-hops",
            "Services that depend on an entity directly or through one other service, with their current owner and lead.",
            ["entityId"], """
            MATCH (v:Entity {id: $entityId})
            MATCH p = (v)-[:RELATED*1..2]-(s:Entity)
            WHERE all(n IN nodes(p)[1..] WHERE n.type = 'SERVICE')
              AND all(r IN relationships(p) WHERE r.kind = '')
            WITH s, min(length(p)) AS hops, collect(last(relationships(p))) AS edges
            UNWIND edges AS e
            MATCH (d:Document)-[:HAS_CHUNK]->(u:TextUnit)
            WHERE u.id IN e.textUnitIds
            WITH s, hops, collect(DISTINCT d.id) AS sources
            OPTIONAL MATCH (team:Entity)-[o:RELATED {kind: 'OWNS'}]->(s)
              WHERE o.validTo IS NULL
            OPTIONAL MATCH (lead:Entity)-[l:RELATED {kind: 'LEADS'}]->(s)
              WHERE l.validTo IS NULL
            RETURN s.name AS service, hops, team.name AS team, lead.name AS lead, sources
            ORDER BY hops, service
            """),
        new QueryTemplate("relationship-count-by-team",
            "How many relationships an entity has, and the teams among its direct neighbours.",
            ["entityId"], """
            MATCH (e:Entity {id: $entityId})-[r:RELATED]-(n:Entity)
            WITH e, count(r) AS relationships, collect(DISTINCT CASE WHEN n.type = 'TEAM' THEN n.name END) AS teams
            RETURN e.name AS entity, relationships, teams
            """),
        new QueryTemplate("documents-mentioning",
            "The documents whose text units mention an entity.",
            ["entityId"], """
            MATCH (d:Document)-[:HAS_CHUNK]->(:TextUnit)-[:MENTIONS]->(e:Entity {id: $entityId})
            RETURN DISTINCT d.id AS document, d.title AS title
            ORDER BY document
            """),
    }.ToDictionary(t => t.Id, StringComparer.Ordinal);

    /// <summary>The list template-select@v1 shows the model as {{templates}}.</summary>
    public static string Catalog => string.Join("; ",
        All.Values.Select(t => $"{t.Id}({string.Join(", ", t.Parameters)}): {t.Description}"));

    /// <summary>Looks the selection up, checks its parameter names and values, and appends the row limit.</summary>
    public static bool TryBind(TemplateSelection selection, int maxRows,
        [NotNullWhen(true)] out string? cypher, [NotNullWhen(true)] out Dictionary<string, object>? parameters,
        [NotNullWhen(false)] out string? rejected)
    {
        cypher = null; parameters = null;
        if (!All.TryGetValue(selection.Template ?? "", out var template))
        { rejected = $"unknown template '{selection.Template}'"; return false; }
        var given = selection.Parameters ?? [];
        if (given.Keys.FirstOrDefault(k => !template.Parameters.Contains(k, StringComparer.Ordinal)) is { } unknown)
        { rejected = $"template '{template.Id}' has no parameter '{unknown}'"; return false; }
        if (template.Parameters.FirstOrDefault(p => !given.ContainsKey(p)) is { } missing)
        { rejected = $"template '{template.Id}' needs '{missing}'"; return false; }
        if (given.FirstOrDefault(p => p.Key.EndsWith("Id", StringComparison.Ordinal) && !EntityId().IsMatch(p.Value)) is { Key: not null } bad)
        { rejected = $"'{bad.Value}' is not an entity id"; return false; }

        parameters = given.ToDictionary(p => p.Key, p => (object)p.Value, StringComparer.Ordinal);
        parameters["limit"] = maxRows;
        cypher = template.Cypher.TrimEnd() + "\nLIMIT $limit";
        rejected = null;
        return true;
    }

    [GeneratedRegex(@"^[a-z]+:[a-z0-9]+(?:-[a-z0-9]+)*$")] private static partial Regex EntityId();
}

public sealed record TemplateParameterDraft(
    [property: Description("Parameter name, as the template declares it")] string Name,
    [property: Description("The value")] string Value);

public sealed record TemplateSelectionDraft(
    [property: Description("A template id from the list, or empty")] string Template,
    [property: Description("A value for every parameter the template declares")] List<TemplateParameterDraft> Parameters);

/// <summary>template-select@v1 on the answering client: the model picks a template id and values, never Cypher.</summary>
public sealed class TemplateSelector([FromKeyedServices("answering")] IChatClient answering,
    [FromKeyedServices("template-select")] QueryPrompt prompt)
{
    public const string FileName = "template-select@v1.txt";

    public async Task<TemplateSelection?> SelectAsync(string question, CancellationToken ct)
    {
        var response = await answering.GetResponseAsync<TemplateSelectionDraft>(
            [new ChatMessage(ChatRole.User, prompt.Render(question, "templates", QueryTemplates.Catalog))],
            new ChatOptions { MaxOutputTokens = 300 }, cancellationToken: ct);
        if (!response.TryGetResult(out var draft) || draft is null || string.IsNullOrWhiteSpace(draft.Template)) return null;
        return new TemplateSelection(draft.Template.Trim(), (draft.Parameters ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name.Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value?.Trim() ?? "", StringComparer.Ordinal));
    }
}

/// <summary>
/// Runs a bound template in a read session with a transaction timeout. The read access mode is chosen by this code,
/// not by a database role, so it is a safeguard, not a boundary (Section 17.4).
/// </summary>
public sealed class TemplateQueryRunner(IDriver driver, IOptions<StorageOptions> storage, IOptions<QueryOptions> options)
{
    public async Task<QueryResult> RunAsync(TemplateSelection selection, CancellationToken ct)
    {
        var max = options.Value.MaxRows;
        if (!QueryTemplates.TryBind(selection, max + 1, out var cypher, out var parameters, out var rejected))
            return new(false, rejected, [], false);

        await using var session = driver.AsyncSession(o => o.WithDatabase(storage.Value.Neo4j.Database)
                                                            .WithDefaultAccessMode(AccessMode.Read));
        var rows = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(cypher, parameters);
            var list = new List<object?[]>();
            await foreach (var record in cursor)
                list.Add([.. record.Values.Values]);
            return list;
        }, tx => tx.WithTimeout(TimeSpan.FromSeconds(options.Value.TimeoutSeconds)));
        ct.ThrowIfCancellationRequested();
        return new(true, null, rows.Take(max).ToList(), rows.Count > max);
    }
}
