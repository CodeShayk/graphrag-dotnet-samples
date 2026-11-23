using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// Word runbooks. Headings come from the outline level, then the style chain, then the style name (Listing 5.5);
/// tables become header=value rows with vMerge and gridSpan handled (Listing 5.6). The first level-1 heading is
/// the title; the source date is the "Last reviewed:" line.
/// </summary>
public sealed class WordParser : IDocumentParser
{
    public bool CanParse(string path) => Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase);

    public async Task<ParseResult> ParseAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        // The package reader needs a seekable stream.
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken);
        buffer.Position = 0;

        using var word = WordprocessingDocument.Open(buffer, false);
        var main = word.MainDocumentPart;
        var body = main?.Document?.Body;
        var styles = main?.StyleDefinitionsPart?.Styles;
        var warnings = new List<ParseWarning>();

        var sections = new List<Section>();
        var headingPath = new List<string>();
        var levels = new List<int>();
        var blocks = new List<Block>();
        string? title = null;

        foreach (var element in body?.ChildElements ?? Enumerable.Empty<DocumentFormat.OpenXml.OpenXmlElement>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (element)
            {
                case Paragraph paragraph:
                {
                    var text = paragraph.InnerText.Trim();
                    if (text.Length == 0) break;
                    if (HeadingLevel(paragraph, styles) is not int level)
                    {
                        blocks.Add(new(BlockKind.Paragraph, text));
                        break;
                    }
                    if (title is null && level == 1 && sections.Count == 0 && blocks.Count == 0)
                    {
                        title = text;                                   // the document title, not a section
                        break;
                    }
                    Flush(sections, headingPath, blocks);
                    while (levels.Count > 0 && levels[^1] >= level)
                    {
                        levels.RemoveAt(levels.Count - 1);
                        headingPath.RemoveAt(headingPath.Count - 1);
                    }
                    levels.Add(level);
                    headingPath.Add(text);
                    break;
                }
                case Table table:
                    blocks.Add(SerializeTable(table, warnings));
                    break;
            }
        }
        Flush(sections, headingPath, blocks);

        var allText = string.Join('\n', sections.SelectMany(s => s.Blocks).Select(b => b.Text));
        return new ParseResult(title ?? Path.GetFileNameWithoutExtension(path), SourceDates.Labelled(allText),
            sections, new Dictionary<string, string>(), warnings);
    }

    private static void Flush(List<Section> sections, List<string> headingPath, List<Block> blocks)
    {
        if (blocks.Count == 0) return;
        sections.Add(new Section([.. headingPath], [.. blocks]));
        blocks.Clear();
    }

    private static int? HeadingLevel(Paragraph paragraph, Styles? styles)
    {
        // 1. Outline level set directly on the paragraph (0-based; 9 means body text).
        if (paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value is int direct && direct < 9)
            return direct + 1;

        // 2. Outline level on the paragraph's style, following basedOn.
        var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        for (var depth = 0; styleId is not null && depth < 10; depth++)
        {
            var style = styles?.Elements<Style>().FirstOrDefault(s => s.StyleId?.Value == styleId);
            if (style is null) break;
            if (style.StyleParagraphProperties?.OutlineLevel?.Val?.Value is int level && level < 9)
                return level + 1;

            // 3. Built-in heading styles keep the name "heading N" in localized templates.
            var name = style.StyleName?.Val?.Value;
            if (name is not null && name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(name.AsSpan(8), out var n))
                return n;

            styleId = style.BasedOn?.Val?.Value;
        }
        return null;
    }

    private static Block SerializeTable(Table table, List<ParseWarning> warnings)
    {
        var rows = new List<List<string>>();
        foreach (var row in table.Elements<TableRow>())
        {
            var above = rows.Count > 0 ? rows[^1] : null;
            var values = new List<string>();
            foreach (var cell in row.Elements<TableCell>())
            {
                if (cell.Elements<Table>().Any())
                    warnings.Add(new("word.table.nested", "Nested table text not serialized"));
                var merge = cell.TableCellProperties?.VerticalMerge;
                var text = merge is not null && merge.Val?.Value != MergedCellValues.Restart
                           && above is not null && values.Count < above.Count
                    ? above[values.Count]                                        // vMerge: copy down
                    : CellText(cell);
                var span = cell.TableCellProperties?.GridSpan?.Val?.Value ?? 1;  // gridSpan: repeat
                values.AddRange(Enumerable.Repeat(text, span));
            }
            rows.Add(values);
        }
        if (rows.Count < 2) return new(BlockKind.Table, string.Join(" | ", rows.SelectMany(r => r)));

        var header = rows[0];
        var lines = new List<string>(rows.Count - 1);
        foreach (var row in rows.Skip(1))
        {
            if (row.Count != header.Count)
                warnings.Add(new("word.table.ragged", $"{row.Count} cells under {header.Count} headers"));
            lines.Add("row: " + string.Join("; ", header.Zip(row, (h, v) => $"{h}={v}")));
        }
        return new(BlockKind.Table, string.Join('\n', lines));
    }

    private static string CellText(TableCell cell) =>
        string.Join(' ', cell.Elements<Paragraph>().Select(p => p.InnerText.Trim())).Trim();
}
