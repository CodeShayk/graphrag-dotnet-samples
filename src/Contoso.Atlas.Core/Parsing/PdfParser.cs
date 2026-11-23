using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace Contoso.Atlas.Core.Parsing;

/// <summary>
/// Text-based PDFs (exported postmortems, contracts). PdfPig segments each page into reading-ordered blocks
/// (Listing 5.9); Atlas then removes repeated header and footer lines (Listing 5.10), takes headings from font
/// size, and rebuilds tables row by row, carrying a table across page breaks with its first and last page.
/// No OCR: a page with images and no letters raises pdf.scanned-page.
/// </summary>
public sealed partial class PdfParser : IDocumentParser
{
    private const double HeadingRatio = 1.15;       // "clearly larger" than the median body size
    private const double ColumnGap = 12;            // a gap wider than this between words separates table cells
    private const double Tolerance = 5;

    private sealed record PdfLine(string Text, double Size, bool Bold);

    private sealed record PdfTable(IReadOnlyList<string> Header, List<List<string>> Rows);

    private sealed record PdfTextBlock(int Page, double Top, double Bottom, double PageHeight, string Text,
        IReadOnlyList<PdfLine>? Lines = null, PdfTable? Table = null, double Left = 0, double Right = 0);

    public bool CanParse(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<ParseResult> ParseAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        if (!source.CanSeek)
        {
            var copy = new MemoryStream();
            await source.CopyToAsync(copy, cancellationToken);
            copy.Position = 0;
            source = copy;
        }

        var warnings = new List<ParseWarning>();
        using var pdf = PdfDocument.Open(source);
        var pageBlocks = new List<PdfTextBlock>();
        foreach (var page in pdf.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page.Letters.Count == 0)
            {
                if (page.GetImages().Any())
                    warnings.Add(new("pdf.scanned-page", "Images but no text; OCR is out of scope", $"page {page.Number}"));
                continue;
            }

            var pageStart = pageBlocks.Count;
            var tables = new List<PdfTextBlock>();
            var words = WithoutTables(page.GetWords(NearestNeighbourWordExtractor.Instance).ToList(), page, tables);
            var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
            var ordered = UnsupervisedReadingOrderDetector.Instance.Get(blocks);

            foreach (var block in ordered.OrderBy(b => b.ReadingOrder))
                pageBlocks.Add(new(page.Number, block.BoundingBox.Top, block.BoundingBox.Bottom, page.Height, block.Text,
                    LinesOf(block), Left: block.BoundingBox.Left, Right: block.BoundingBox.Right));

            ColumnOrder(pageBlocks, pageStart, page.Width);
            PlaceTables(pageBlocks, pageStart, tables);
        }

        var margins = RepeatedMargins(pageBlocks, pdf.NumberOfPages);
        var dropped = pageBlocks.RemoveAll(b => InMargin(b) && b.Table is null && margins.Contains(MarginKey(b.Text)));
        if (dropped > 0)
            warnings.Add(new("pdf.margin-lines-removed", $"{dropped} repeated header or footer blocks dropped"));

        var (title, sections) = BuildSections(pageBlocks);
        var allText = string.Join('\n', sections.SelectMany(s => s.Blocks).Select(b => b.Text));
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["pages"] = pdf.NumberOfPages.ToString() };
        return new ParseResult(title ?? Path.GetFileNameWithoutExtension(path), SourceDates.Labelled(allText),
            sections, metadata, warnings);
    }

    private static HashSet<string> RepeatedMargins(IReadOnlyList<PdfTextBlock> blocks, int pageCount)
    {
        if (pageCount < 3) return [];
        return blocks
            .Where(b => b.Top > b.PageHeight * 0.92 || b.Bottom < b.PageHeight * 0.08)   // origin is bottom-left
            .GroupBy(b => MarginKey(b.Text))
            .Where(g => g.Select(b => b.Page).Distinct().Count() >= pageCount * 0.6)
            .Select(g => g.Key)
            .ToHashSet();
    }

    private static bool InMargin(PdfTextBlock b) => b.Top > b.PageHeight * 0.92 || b.Bottom < b.PageHeight * 0.08;

    private static string MarginKey(string text) =>
        Digits().Replace(text.Trim().ToLowerInvariant(), "#");                // "Page 3 of 8" -> "page # of #"

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    private static List<PdfLine> LinesOf(TextBlock block) =>
        [.. block.TextLines.Select(line =>
        {
            var letters = line.Words.SelectMany(w => w.Letters).ToList();
            return new PdfLine(line.Text,
                letters.Count > 0 ? letters.Average(l => l.PointSize) : 0,
                letters.Count > 0 && letters.All(IsBold));
        })];

    private static bool IsBold(Letter letter) =>
        letter.FontName?.Contains("Bold", StringComparison.OrdinalIgnoreCase) == true;

    // PdfPig's unsupervised detector can return two text columns row by row (left, right, left, right). Within a run
    // of narrow blocks that has blocks in both halves of the page, read the left column top to bottom, then the right.
    private static void ColumnOrder(List<PdfTextBlock> blocks, int start, double pageWidth)
    {
        var page = blocks.GetRange(start, blocks.Count - start);
        var body = page.Where(b => !InMargin(b)).ToList();
        if (body.Count < 2) return;
        var contentWidth = body.Max(b => b.Right) - body.Min(b => b.Left);
        bool Narrow(PdfTextBlock b) => !InMargin(b) && Width(b) < contentWidth * 0.6;

        var result = new List<PdfTextBlock>();
        for (var i = 0; i < page.Count;)
        {
            if (!Narrow(page[i])) { result.Add(page[i++]); continue; }
            var run = new List<PdfTextBlock>();
            while (i < page.Count && Narrow(page[i])) run.Add(page[i++]);
            var mid = pageWidth / 2;
            if (run.Any(b => b.Left < mid) && run.Any(b => b.Left >= mid))
                run = [.. run.OrderBy(b => b.Left < mid ? 0 : 1).ThenByDescending(b => b.Top)];
            result.AddRange(run);
        }
        blocks.RemoveRange(start, blocks.Count - start);
        blocks.AddRange(result);
    }

    private static double Width(PdfTextBlock b) => b.Right - b.Left;

    private static void PlaceTables(List<PdfTextBlock> blocks, int start, List<PdfTextBlock> tables)
    {
        foreach (var table in tables.OrderByDescending(t => t.Top))
        {
            var index = blocks.FindIndex(start, b => b.Table is null && b.Top < table.Top);
            blocks.Insert(index < 0 ? blocks.Count : index, table);
        }
    }

    // Table rebuild: group words into lines by baseline, take a bold header line's cell positions as column starts,
    // assign each later word group to the nearest column start on its left, and stop at the first line that isn't
    // a row (a paragraph running across the columns, or a heading).
    private static List<Word> WithoutTables(List<Word> words, Page page, List<PdfTextBlock> tables)
    {
        var lines = words
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .GroupBy(w => Math.Round(w.Letters[0].StartBaseLine.Y))
            .OrderByDescending(g => g.Key)
            .Select(g => g.OrderBy(w => w.BoundingBox.Left).ToList())
            .ToList();
        var used = new HashSet<Word>();

        for (var i = 0; i < lines.Count; i++)
        {
            var header = Groups(lines[i]);
            if (header.Count < 2 || !lines[i].SelectMany(w => w.Letters).All(IsBold)) continue;

            var columns = header.Select(g => g[0].BoundingBox.Left).ToList();
            var size = lines[i].SelectMany(w => w.Letters).Average(l => l.PointSize);
            var rows = new List<List<string>>();
            var j = i + 1;
            for (; j < lines.Count; j++)
            {
                var groups = Groups(lines[j]);
                var lineSize = lines[j].SelectMany(w => w.Letters).Average(l => l.PointSize);
                var gap = lines[j - 1].Min(w => w.BoundingBox.Bottom) - lines[j].Max(w => w.BoundingBox.Top);
                var inMargin = lines[j].Min(w => w.BoundingBox.Bottom) < page.Height * 0.08;
                if (lineSize > size * HeadingRatio || gap > size * 2.5 || inMargin || !FitsColumns(groups, columns)) break;

                var cells = Enumerable.Repeat("", columns.Count).ToList();
                foreach (var group in groups)
                    cells[ColumnOf(group, columns)] = string.Join(' ', group.Select(w => w.Text.Trim()));
                if (cells[0].Length > 0 || rows.Count == 0) rows.Add(cells);
                else                                                         // a wrapped cell: continue the row above
                    for (var c = 0; c < cells.Count; c++)
                        if (cells[c].Length > 0) rows[^1][c] = (rows[^1][c] + " " + cells[c]).Trim();
            }

            var tableLines = lines.GetRange(i, j - i);
            foreach (var w in tableLines.SelectMany(l => l)) used.Add(w);
            var top = tableLines.SelectMany(l => l).Max(w => w.BoundingBox.Top);
            var bottom = tableLines.SelectMany(l => l).Min(w => w.BoundingBox.Bottom);
            var headerCells = header.Select(g => string.Join(' ', g.Select(w => w.Text.Trim()))).ToList();
            tables.Add(new PdfTextBlock(page.Number, top, bottom, page.Height,
                TableRows.Serialize([headerCells, .. rows]), Table: new PdfTable(headerCells, rows), Left: columns[0],
                Right: tableLines.SelectMany(l => l).Max(w => w.BoundingBox.Right)));
            i = j - 1;
        }
        return [.. words.Where(w => !used.Contains(w))];
    }

    private static List<List<Word>> Groups(List<Word> line)
    {
        var groups = new List<List<Word>>();
        foreach (var word in line)
        {
            if (groups.Count > 0 && word.BoundingBox.Left - groups[^1][^1].BoundingBox.Right <= ColumnGap)
                groups[^1].Add(word);
            else
                groups.Add([word]);
        }
        return groups;
    }

    private static int ColumnOf(List<Word> group, List<double> columns)
    {
        var left = group[0].BoundingBox.Left;
        var index = 0;
        for (var c = 0; c < columns.Count; c++)
            if (columns[c] <= left + Tolerance) index = c;
        return index;
    }

    private static bool FitsColumns(List<List<Word>> groups, List<double> columns) =>
        groups.Count > 0
        && groups[0][0].BoundingBox.Left >= columns[0] - Tolerance
        && groups.All(g =>
        {
            var column = ColumnOf(g, columns);
            return column + 1 >= columns.Count || g[^1].BoundingBox.Right <= columns[column + 1] - 2;
        });

    private static (string? Title, List<Section> Sections) BuildSections(List<PdfTextBlock> blocks)
    {
        var bodySizes = blocks.Where(b => b.Lines is not null).SelectMany(b => b.Lines!)
            .Select(l => Math.Round(l.Size, 1)).Order().ToList();
        var median = bodySizes.Count > 0 ? bodySizes[bodySizes.Count / 2] : 10;
        var headingSizes = bodySizes.Where(s => s >= median * HeadingRatio)
            .Select(s => Math.Round(s * 2) / 2).Distinct().OrderDescending().ToList();
        int LevelOf(double size) => headingSizes.IndexOf(Math.Round(size * 2) / 2) + 1;

        var sections = new List<Section>();
        var headingPath = new List<string>();
        var levels = new List<int>();
        var current = new List<Block>();
        string? title = null;
        int lastTableIndex = -1;           // index in `current` of a table that may continue on the next page
        PdfTable? lastTable = null;

        void Flush()
        {
            if (current.Count > 0) sections.Add(new Section([.. headingPath], [.. current]));
            current.Clear();
            lastTable = null;
        }

        foreach (var block in blocks)
        {
            if (block.Table is { } table)
            {
                var previous = lastTable is not null ? current[lastTableIndex] : null;
                if (previous is not null && lastTable!.Header.SequenceEqual(table.Header) && block.Page > (previous.LastPage ?? previous.Page))
                {
                    lastTable.Rows.AddRange(table.Rows);                     // the repeated header line is dropped
                    current[lastTableIndex] = previous with
                    {
                        Text = TableRows.Serialize([lastTable.Header, .. lastTable.Rows]),
                        LastPage = block.Page,
                    };
                }
                else
                {
                    current.Add(new Block(BlockKind.Table, block.Text, block.Page));
                    lastTableIndex = current.Count - 1;
                    lastTable = new PdfTable(table.Header, [.. table.Rows]);
                }
                continue;
            }

            var run = new List<string>();
            void EndRun()
            {
                if (run.Count == 0) return;
                current.Add(new Block(BlockKind.Paragraph, string.Join('\n', run).Trim(), block.Page));
                lastTable = null;
                run.Clear();
            }

            foreach (var line in block.Lines ?? [])
            {
                var level = line.Size >= median * HeadingRatio ? LevelOf(line.Size) : 0;
                if (level == 0)
                {
                    run.Add(line.Text);
                    continue;
                }
                EndRun();
                if (title is null && level == 1 && sections.Count == 0 && current.Count == 0)
                {
                    title = line.Text.Trim();                               // the document title, not a section
                    continue;
                }
                Flush();
                while (levels.Count > 0 && levels[^1] >= level)
                {
                    levels.RemoveAt(levels.Count - 1);
                    headingPath.RemoveAt(headingPath.Count - 1);
                }
                levels.Add(level);
                headingPath.Add(line.Text.Trim());
            }
            EndRun();
        }
        Flush();
        return (title, sections);
    }
}
