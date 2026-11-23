using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace CorpusGenerator;

internal static class WordWriter
{
    public static void Write(string[] lines, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var customHeading = lines.FirstOrDefault(l => l.StartsWith("!headingstyle ", StringComparison.Ordinal))?[14..].Trim();

        using var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        var styles = main.AddNewPart<StyleDefinitionsPart>();
        styles.Styles = BuildStyles(customHeading);

        var body = new Body();
        var tableRows = new List<string[]>();

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith('|'))
            {
                tableRows.Add([.. line.Trim('|').Split('|').Select(c => c.Trim())]);
                continue;
            }
            if (tableRows.Count > 0)
            {
                body.Append(BuildTable(tableRows));
                tableRows.Clear();
            }
            if (line.Length == 0 || line.StartsWith('!')) continue;

            if (line.StartsWith("## ", StringComparison.Ordinal))
                body.Append(Paragraph(line[3..], "Heading2"));
            else if (line.StartsWith("# ", StringComparison.Ordinal))
                body.Append(Paragraph(line[2..], customHeading ?? "Heading1"));
            else
                body.Append(Paragraph(line, null));
        }
        if (tableRows.Count > 0) body.Append(BuildTable(tableRows));

        body.Append(new SectionProperties());
        main.Document = new Document(body);
        main.Document.Save();
    }

    private static Paragraph Paragraph(string text, string? styleId)
    {
        var paragraph = new Paragraph();
        if (styleId is not null)
            paragraph.Append(new ParagraphProperties(new ParagraphStyleId { Val = styleId }));
        paragraph.Append(new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
        return paragraph;
    }

    private static Table BuildTable(List<string[]> rows)
    {
        var table = new Table(new TableProperties(
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4 },
                new BottomBorder { Val = BorderValues.Single, Size = 4 },
                new LeftBorder { Val = BorderValues.Single, Size = 4 },
                new RightBorder { Val = BorderValues.Single, Size = 4 },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })));

        for (var r = 0; r < rows.Count; r++)
        {
            var row = new TableRow();
            for (var c = 0; c < rows[r].Length; c++)
            {
                var value = rows[r][c];
                var continuesAbove = value == "^";
                var nextContinues = r + 1 < rows.Count && c < rows[r + 1].Length && rows[r + 1][c] == "^";
                var cell = new TableCell();
                var properties = new TableCellProperties();
                if (continuesAbove)
                    properties.Append(new VerticalMerge());                                    // continuation
                else if (nextContinues)
                    properties.Append(new VerticalMerge { Val = MergedCellValues.Restart });
                cell.Append(properties);
                cell.Append(Paragraph(continuesAbove ? "" : value, null));
                row.Append(cell);
            }
            table.Append(row);
        }
        return table;
    }

    private static Styles BuildStyles(string? customHeading)
    {
        var styles = new Styles(
            new Style(new StyleName { Val = "Normal" }) { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true },
            HeadingStyle("Heading1", "heading 1", 0),
            HeadingStyle("Heading2", "heading 2", 1));

        if (customHeading is not null)
        {
            // A team template's own heading style: no outline level of its own, based on Heading1.
            styles.Append(new Style(
                new StyleName { Val = "Runbook Heading" },
                new BasedOn { Val = "Heading1" },
                new NextParagraphStyle { Val = "Normal" })
            { Type = StyleValues.Paragraph, StyleId = customHeading, CustomStyle = true });
        }
        return styles;
    }

    private static Style HeadingStyle(string id, string name, int outlineLevel) =>
        new(new StyleName { Val = name },
            new BasedOn { Val = "Normal" },
            new NextParagraphStyle { Val = "Normal" },
            new StyleParagraphProperties(new OutlineLevel { Val = outlineLevel }),
            new StyleRunProperties(new Bold(), new FontSize { Val = outlineLevel == 0 ? "32" : "26" }))
        { Type = StyleValues.Paragraph, StyleId = id };
}
