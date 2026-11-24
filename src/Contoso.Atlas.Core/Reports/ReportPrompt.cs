using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Reports;

/// <summary>
/// prompts/community-report@v1.txt (Listing 12.2) as the system message, and the rendered &lt;community&gt; rows as the
/// user message. <see cref="Version"/> is the file's first line, stored on every report as PromptVersion.
/// </summary>
public sealed class ReportPrompt(string template)
{
    public const string FileName = "community-report@v1.txt";

    public static ReportPrompt Load(string promptsDirectory) =>
        new(File.ReadAllText(Path.Combine(promptsDirectory, FileName)).ReplaceLineEndings("\n").TrimEnd('\n'));

    public string Template => template;

    /// <summary>"community-report@v1", from the "prompt: …" line.</summary>
    public string Version { get; } = template.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    public List<ChatMessage> Render(string contextText) =>
    [
        new(ChatRole.System, template),
        new(ChatRole.User, contextText),
    ];
}

/// <summary>Findings are stored as JSON: a Neo4j property can't hold a list of maps, and PostgreSQL keeps them as jsonb.</summary>
public static class FindingsJson
{
    /// <summary>Chapter 20: a report's scoped variant as one JSON value (null when it has none).</summary>
    public static string? SerializeVariant(CommunityReport? variant) => variant is null ? null : JsonSerializer.Serialize(variant, Options);

    public static CommunityReport? DeserializeVariant(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CommunityReport>(json, Options);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize(IReadOnlyList<Finding> findings) => JsonSerializer.Serialize(findings, Options);

    public static IReadOnlyList<Finding> Deserialize(string json) =>
        JsonSerializer.Deserialize<List<Finding>>(json, Options) ?? [];
}

/// <summary>Section 12.2's arithmetic: X ≤ ⌊(C − O) ÷ r⌋ − P.</summary>
public static class ReportBudget
{
    public const int LoadedContext = 8192;     // atlas-qwen3-8k
    public const int OutputReserve = 1500;     // the report's MaxOutputTokens

    /// <param name="loadedContext">C, in model tokens.</param>
    /// <param name="outputReserve">O, in model tokens.</param>
    /// <param name="ratio">r, the tokenizer mismatch measured in Chapter 6 (1.3 at the top of the published range).</param>
    /// <param name="templateTokens">P, the template and instructions in tiktoken tokens.</param>
    public static int ContextBudget(int loadedContext, int outputReserve, double ratio, int templateTokens) =>
        (int)Math.Floor((loadedContext - outputReserve) / ratio) - templateTokens;
}
