using System.Text;
using AngleSharp.Html.Parser;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace Contoso.Atlas.Core.Baseline;

/// <summary>One corpus file read as a plain string by the baseline.</summary>
public sealed record BaselineDocument(string DocumentId, string SourcePath, string Text);

/// <summary>
/// The baseline's deliberately crude extractor: the simplest tool per format, no structure kept.
/// Markdown and text are read as UTF-8 (Windows-1252 notes decode with replacement characters), HTML keeps the
/// body's whole text content (navigation and hidden text included), Word joins paragraphs with newlines and a
/// table's cells with spaces, and PDF concatenates each page's text in content-stream order. Chapter 5 replaces it.
/// </summary>
public static class PlainTextExtractor
{
    public static IReadOnlySet<string> SupportedExtensions { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".html", ".htm", ".docx", ".pdf" };

    /// <summary>Reads every document in a corpus folder (acl.json and unknown files are skipped), in path order.</summary>
    public static async Task<IReadOnlyList<BaselineDocument>> LoadCorpusAsync(string corpusDirectory, CancellationToken ct)
    {
        var documents = new List<BaselineDocument>();
        foreach (var path in Directory.EnumerateFiles(corpusDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (!SupportedExtensions.Contains(Path.GetExtension(path))) continue;
            var relative = Path.GetRelativePath(corpusDirectory, path).Replace(Path.DirectorySeparatorChar, '/');
            documents.Add(new BaselineDocument(DocumentId(path), relative, await ExtractAsync(path, ct)));
        }
        return documents;
    }

    /// <summary>The Atlas id of a corpus file: DOC- followed by its corpus id, which is the file name.</summary>
    public static string DocumentId(string path) => "DOC-" + Path.GetFileNameWithoutExtension(path);

    public static async Task<string> ExtractAsync(string path, CancellationToken ct)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".md" or ".txt":
                return await File.ReadAllTextAsync(path, Encoding.UTF8, ct);

            case ".html" or ".htm":
            {
                await using var stream = File.OpenRead(path);
                using var page = await new HtmlParser().ParseDocumentAsync(stream, ct);
                return page.Body?.TextContent ?? "";
            }

            case ".docx":
            {
                using var word = WordprocessingDocument.Open(path, false);
                var body = word.MainDocumentPart?.Document?.Body;
                if (body is null) return "";
                var parts = new List<string>();
                foreach (var element in body.ChildElements)
                {
                    if (element is Paragraph paragraph)
                        parts.Add(paragraph.InnerText);
                    else if (element is Table table)
                        parts.Add(string.Join(' ', table.Descendants<TableCell>().Select(c => c.InnerText)));
                }
                return string.Join('\n', parts);
            }

            case ".pdf":
            {
                using var pdf = PdfDocument.Open(path);
                return string.Join('\n', pdf.GetPages().Select(p => p.Text));
            }

            default:
                throw new NotSupportedException($"The baseline extractor can't read '{Path.GetExtension(path)}' files.");
        }
    }
}
