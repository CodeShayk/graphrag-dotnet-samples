using Contoso.Atlas.Core.Chunking;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Extraction;

public sealed class ExtractionPrompts(string extraction, string gleaning, string continuation, string claims)
{
    public string Gleaning => gleaning;          // prompts/gleaning@v1.txt
    public string Continuation => continuation;  // prompts/continuation@v1.txt

    /// <summary>"extraction@v1", from the extraction prompt's first line (Chapter 13's extract stage records it).</summary>
    public string Version => extraction.Split('\n')[0].Replace("prompt:", "", StringComparison.Ordinal).Trim();

    public List<ChatMessage> Render(string unitText) => Build(extraction, unitText);  // extraction@v1
    public List<ChatMessage> RenderClaims(string unitText) => Build(claims, unitText); // claims@v1

    /// <summary>Loads extraction@v1, gleaning@v1, continuation@v1 and claims@v1 from the prompts folder.</summary>
    public static ExtractionPrompts Load(string promptsDirectory)
    {
        string Read(string name) => File.ReadAllText(Path.Combine(promptsDirectory, name)).ReplaceLineEndings("\n").TrimEnd('\n');
        return new ExtractionPrompts(Read("extraction@v1.txt"), Read("gleaning@v1.txt"),
            Read("continuation@v1.txt"), Read("claims@v1.txt"));
    }

    static List<ChatMessage> Build(string system, string unitText) =>
    [
        new(ChatRole.System, system),
        new(ChatRole.User,
            "<context>" + Neutralize(UnitText.ContextLine(unitText)) + "</context>\n"
            + "<excerpt>\n" + Neutralize(UnitText.Body(unitText)) + "\n</excerpt>"),
    ];

    // Unit text must not be able to close or open a delimiter.
    static string Neutralize(string text) => text
        .Replace("<context>", "[context]", StringComparison.OrdinalIgnoreCase)
        .Replace("</context>", "[/context]", StringComparison.OrdinalIgnoreCase)
        .Replace("<excerpt>", "[excerpt]", StringComparison.OrdinalIgnoreCase)
        .Replace("</excerpt>", "[/excerpt]", StringComparison.OrdinalIgnoreCase);
}
