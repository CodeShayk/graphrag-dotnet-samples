using System.Security.Cryptography;
using System.Text;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Embeddings;

public sealed class EmbeddingInputs(TokenCounter counter, IOptions<EmbeddingOptions> options)
{
    public const string DocumentPrefix = "search_document: ";
    public const string QueryPrefix = "search_query: ";
    public const string PrefixConvention = "nomic-task-v1";   // recorded in EmbeddingSpace.Prefixes

    // aliases: the distinct mention names Chapter 8 resolved into this entity
    public string ForEntity(GraphEntity entity, IReadOnlyList<string> aliases)
    {
        var aliasLine = aliases.Count == 0 ? "" : $" Also called: {string.Join(", ", aliases)}.";
        return Cap($"{DocumentPrefix}{entity.Name} ({entity.Type}).{aliasLine} {entity.Description}");
    }

    public string ForTextUnit(TextUnit unit) => Cap(DocumentPrefix + unit.Text);

    public string ForQuery(string question) => Cap(QueryPrefix + question.Trim());

    // Chapter 12, Listing 12.8: the shortened form of a report, without the explanations
    public string ForReport(CommunityReport report)
    {
        var findings = string.Join(" ", report.Findings.Select(f => f.Summary));
        return Cap($"{DocumentPrefix}{report.Title}. {report.Summary} {findings}");
    }

    private string Cap(string input)
    {
        int limit = options.Value.MaxInputTokens;     // Atlas:Embedding:MaxInputTokens, default 1400
        int tokens = counter.Count(input);
        return tokens <= limit
            ? input
            : throw new InvalidOperationException(
                $"Embedding input of {tokens} tokens exceeds the {limit}-token cap; shorten it before embedding.");
    }

    /// <summary>
    /// SHA-256 over the exact input string, lowercase hex: stored as embeddingInputHash, so an unchanged input in an
    /// unchanged space is skipped and the stored vector serves as the cache.
    /// </summary>
    public static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
