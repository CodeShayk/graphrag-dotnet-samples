namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// Plain-text handoff notes: strict UTF-8 with a Windows-1252 fallback, one section with an empty heading path,
/// blank lines separating paragraph blocks, shorthand kept verbatim. A note has no title of its own, so its
/// title is its id. The source date is an ISO date written in the note, else the Monday of the ISO week in the id
/// (HO-2025-W37).
/// </summary>
public sealed class PlainTextParser : IDocumentParser
{
    public bool CanParse(string path) => Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase);

    public async Task<ParseResult> ParseAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        var (text, warnings) = await TextDecoder.DecodeAsync(source, cancellationToken);
        var paragraphs = text.ReplaceLineEndings("\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => new Block(BlockKind.Paragraph, p))
            .ToList();

        var corpusId = Path.GetFileNameWithoutExtension(path);
        IReadOnlyList<Section> sections = paragraphs.Count > 0 ? [new Section([], paragraphs)] : [];
        return new ParseResult(corpusId, SourceDates.ForHandoff(corpusId, text), sections,
            new Dictionary<string, string>(), warnings);
    }
}
