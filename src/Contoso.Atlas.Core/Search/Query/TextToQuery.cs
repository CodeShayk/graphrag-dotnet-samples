using System.ComponentModel;
using Contoso.Atlas.Core.Search.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Contoso.Atlas.Core.Search.Query;

/// <summary>The whitelisted tables and columns text-to-sql@v1 sees as {{schema}} (Listing 9.8's tables, Chapter 17's grants).</summary>
public static class QuerySchema
{
    public const string Description =
        "documents(id text, title text, source_date date, acl_group text, format text); " +
        "text_units(id text, document_id text, chunk_index int, text text, section_paths text[], acl_group text); " +
        "entities(id text, name text, type text, description text, degree int, acl_groups text[]); " +
        "mentions(text_unit_id text, entity_id text); " +
        "relationships(source_id text, target_id text, kind text, description text, weight double precision, " +
        "text_unit_ids text[], valid_from date, valid_to date); " +
        "communities(id text, level int, parent_id text, size int); " +
        "community_members(community_id text, entity_id text); " +
        "community_reports(community_id text, level int, title text, summary text, impact double precision, " +
        "source_document_ids text[], acl_groups text[])";
}

/// <summary>A prompt file with {{question}} and one other placeholder; the question is data inside &lt;question&gt; tags.</summary>
public sealed class QueryPrompt(string template)
{
    public string Template => template;

    public string Version { get; } = template.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    public static QueryPrompt Load(string promptsDirectory, string fileName) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, fileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Render(string question, string placeholder, string value) =>
        template.Replace("{{" + placeholder + "}}", value, StringComparison.Ordinal)
                .Replace("{{question}}", RouterPrompt.Neutralize(question.Trim()), StringComparison.Ordinal);
}

public sealed record QueryParameterDraft(
    [property: Description("Parameter name without the @, such as p1")] string Name,
    [property: Description("The literal value, as text")] string Value);

public sealed record GeneratedQueryDraft(
    [property: Description("One PostgreSQL SELECT statement using @p1, @p2 ... for values, or empty")] string Sql,
    [property: Description("The value of every parameter the statement uses")] List<QueryParameterDraft> Parameters);

/// <summary>text-to-sql@v1 on the answering client: the model writes SQL; the runner decides whether it runs.</summary>
public sealed class TextToSql([FromKeyedServices("answering")] IChatClient answering, [FromKeyedServices("text-to-sql")] QueryPrompt prompt)
{
    public const string FileName = "text-to-sql@v1.txt";

    public async Task<GeneratedQuery?> GenerateAsync(string question, CancellationToken ct)
    {
        var response = await answering.GetResponseAsync<GeneratedQueryDraft>(
            [new ChatMessage(ChatRole.User, prompt.Render(question, "schema", QuerySchema.Description))],
            new ChatOptions { MaxOutputTokens = 800 }, cancellationToken: ct);
        if (!response.TryGetResult(out var draft) || draft is null || string.IsNullOrWhiteSpace(draft.Sql)) return null;
        return new GeneratedQuery(draft.Sql.Trim(),
            (draft.Parameters ?? []).Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .GroupBy(p => p.Name.TrimStart('@'), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Value ?? "", StringComparer.Ordinal));
    }
}
