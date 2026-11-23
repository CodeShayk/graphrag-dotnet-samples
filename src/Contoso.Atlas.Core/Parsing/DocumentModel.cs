namespace Contoso.Atlas.Core.Parsing;

public enum SourceFormat { Markdown, Word, Html, Pdf, PlainText }

public enum BlockKind { Paragraph, List, Table, Code }

public sealed record Block(BlockKind Kind, string Text, int? Page = null, bool Hidden = false, int? LastPage = null);

public sealed record Section(IReadOnlyList<string> HeadingPath, IReadOnlyList<Block> Blocks);

public sealed record Document(
    string Id,                  // DOC-ADR-0051
    string SourcePath,          // relative to the corpus root
    SourceFormat Format,
    string Title,
    DateOnly? SourceDate,
    string AclGroup,            // eng-all or fin-eng-restricted
    string ContentHash,
    IReadOnlyList<Section> Sections,
    IReadOnlyDictionary<string, string> Metadata);

public sealed record ParseWarning(string Code, string Detail, string? Location = null);

public sealed record ParseResult(
    string Title,
    DateOnly? SourceDate,
    IReadOnlyList<Section> Sections,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<ParseWarning> Warnings);

public interface IDocumentParser
{
    bool CanParse(string path);
    Task<ParseResult> ParseAsync(Stream source, string path, CancellationToken cancellationToken);
}
