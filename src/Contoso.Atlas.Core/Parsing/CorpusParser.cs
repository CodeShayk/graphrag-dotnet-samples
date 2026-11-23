using System.Text.Json;

namespace Contoso.Atlas.Core.Parsing;

public sealed record ParseReportEntry(
    string Id, string SourcePath, SourceFormat Format, string Title, string AclGroup, DateOnly? SourceDate,
    string ContentHash, int Sections, int Blocks, int Tables, int? Pages, string? DuplicateOf,
    IReadOnlyList<ParseWarning> Warnings);

public sealed record ParseFailure(string SourcePath, string Error);

public sealed record FormatTotals(int Files, int Parsed, int Failed);

public sealed record DuplicatePair(string Canonical, string Duplicate, double Jaccard, string Code);

/// <summary>
/// The per-run parse report (Section 5.7): one entry per document, totals per format, duplicate pairs, and the
/// pairs between the near-miss floor and the threshold so you can see what moving the threshold would catch.
/// Parsed plus failed must equal the files read.
/// </summary>
public sealed record ParseReport(
    string Corpus, int FilesRead, int Parsed, int Failed, int Distinct, bool Reconciled,
    IReadOnlyDictionary<string, FormatTotals> ByFormat,
    IReadOnlyList<ParseReportEntry> Documents,
    IReadOnlyList<ParseFailure> Failures,
    IReadOnlyList<DuplicatePair> Duplicates,
    IReadOnlyList<DuplicatePair> NearMisses,
    IReadOnlyList<string> BoilerplateSuspects);

public sealed record CorpusParseRun(IReadOnlyList<Document> Documents, ParseReport Report)
{
    /// <summary>The documents later stages read: duplicates (metadata duplicateOf) are skipped.</summary>
    public IReadOnlyList<Document> Distinct => [.. Documents.Where(d => !d.Metadata.ContainsKey(CorpusParser.DuplicateOfKey))];

    public IReadOnlyList<ParseWarning> WarningsFor(string documentId) =>
        Report.Documents.FirstOrDefault(d => d.Id == documentId)?.Warnings ?? [];

    public bool HasHiddenText(string documentId) => WarningsFor(documentId).Any(w => w.Code == "html.hidden-text");
}

/// <summary>Parses every document in a corpus folder with the parser for its format and writes the parse report.</summary>
public sealed class CorpusParser
{
    public const string AclManifestFile = "acl.json";
    public const string AliasFile = "aliases.json";
    public const string DuplicateOfKey = "duplicateOf";

    /// <summary>Files at the corpus root that describe the corpus rather than belong to it.</summary>
    public static IReadOnlySet<string> ManifestFiles { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AclManifestFile, AliasFile };

    public static IReadOnlyList<IDocumentParser> DefaultParsers { get; } =
        [new MarkdownParser(), new WordParser(), new WikiHtmlParser(), new PdfParser(), new PlainTextParser()];

    public int ShingleSize { get; init; } = 5;
    public double Threshold { get; init; } = 0.8;
    public double NearMissFloor { get; init; } = 0.5;

    public static SourceFormat? FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".md" => SourceFormat.Markdown,
        ".docx" => SourceFormat.Word,
        ".html" or ".htm" => SourceFormat.Html,
        ".pdf" => SourceFormat.Pdf,
        ".txt" => SourceFormat.PlainText,
        _ => null,
    };

    public static Dictionary<string, string> LoadAclManifest(string corpusRoot)
    {
        var path = Path.Combine(corpusRoot, AclManifestFile);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []
            : [];
    }

    /// <summary>Every document file under the corpus root, in ordinal path order, manifests excluded.</summary>
    public static IReadOnlyList<string> DocumentFiles(string corpusRoot) =>
        [.. Directory.EnumerateFiles(corpusRoot, "*", SearchOption.AllDirectories)
            .Where(f => !ManifestFiles.Contains(Path.GetFileName(f)))
            .Order(StringComparer.Ordinal)];

    /// <summary>Parses one file and builds its document (id, ACL group and hash assigned in one place).</summary>
    public static async Task<(Document Document, IReadOnlyList<ParseWarning> Warnings)> ParseFileAsync(
        string corpusRoot, string path, DocumentBuilder builder, CancellationToken cancellationToken)
    {
        var format = FormatOf(path) ?? throw new NotSupportedException($"No parser for '{Path.GetExtension(path)}' files.");
        var parser = DefaultParsers.First(p => p.CanParse(path));
        await using var stream = File.OpenRead(path);
        var parsed = await parser.ParseAsync(stream, path, cancellationToken);
        var relative = Path.GetRelativePath(corpusRoot, path).Replace('\\', '/');
        return builder.Build(relative, format, parsed);
    }

    public async Task<CorpusParseRun> ParseAsync(string corpusRoot, CancellationToken cancellationToken)
    {
        var builder = new DocumentBuilder(LoadAclManifest(corpusRoot));
        var files = DocumentFiles(corpusRoot);
        var documents = new List<Document>();
        var warnings = new Dictionary<string, List<ParseWarning>>(StringComparer.Ordinal);
        var failures = new List<ParseFailure>();
        var formats = new Dictionary<string, (int Files, int Parsed, int Failed)>(StringComparer.Ordinal);

        foreach (var path in files)
        {
            var relative = Path.GetRelativePath(corpusRoot, path).Replace('\\', '/');
            var formatName = FormatOf(path)?.ToString() ?? "Unknown";
            var totals = formats.GetValueOrDefault(formatName);
            try
            {
                var (document, documentWarnings) = await ParseFileAsync(corpusRoot, path, builder, cancellationToken);
                documents.Add(document);
                warnings[document.Id] = [.. documentWarnings];
                formats[formatName] = (totals.Files + 1, totals.Parsed + 1, totals.Failed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new ParseFailure(relative, $"{ex.GetType().Name}: {ex.Message}"));
                formats[formatName] = (totals.Files + 1, totals.Parsed, totals.Failed + 1);
            }
        }

        var boilerplate = FlagBoilerplate(documents, warnings);
        var (duplicates, nearMisses) = FindDuplicates(documents);
        foreach (var pair in duplicates)
        {
            var index = documents.FindIndex(d => d.Id == pair.Duplicate);
            if (documents[index].Metadata.ContainsKey(DuplicateOfKey)) continue;     // already marked against a lower page
            documents[index] = documents[index] with
            {
                Metadata = new Dictionary<string, string>(documents[index].Metadata) { [DuplicateOfKey] = pair.Canonical },
            };
            warnings[pair.Duplicate].Add(new(pair.Code, $"{pair.Duplicate} duplicates {pair.Canonical} (Jaccard {pair.Jaccard:F2})"));
        }

        var entries = documents.Select(d => new ParseReportEntry(
            d.Id, d.SourcePath, d.Format, d.Title, d.AclGroup, d.SourceDate, d.ContentHash, d.Sections.Count,
            d.Sections.Sum(s => s.Blocks.Count), d.Sections.Sum(s => s.Blocks.Count(b => b.Kind == BlockKind.Table)),
            d.Metadata.TryGetValue("pages", out var pages) ? int.Parse(pages) : null,
            d.Metadata.GetValueOrDefault(DuplicateOfKey), warnings[d.Id])).ToList();

        var report = new ParseReport(
            Path.GetFileName(corpusRoot.TrimEnd('/', '\\')), files.Count, documents.Count, failures.Count,
            documents.Count(d => !d.Metadata.ContainsKey(DuplicateOfKey)),
            documents.Count + failures.Count == files.Count,
            formats.OrderBy(f => f.Key, StringComparer.Ordinal)
                .ToDictionary(f => f.Key, f => new FormatTotals(f.Value.Files, f.Value.Parsed, f.Value.Failed)),
            entries, failures, duplicates, nearMisses, boilerplate);
        return new CorpusParseRun(documents, report);
    }

    private static string PlainText(Document d) =>
        string.Join(' ', d.Sections.SelectMany(s => s.HeadingPath.Concat(s.Blocks.Select(b => b.Text))));

    // Exact duplicates share a content hash; near-duplicates share word shingles. Only wiki pages are compared.
    // Within a pair, the page with the lower wiki number is canonical.
    private (List<DuplicatePair> Duplicates, List<DuplicatePair> NearMisses) FindDuplicates(List<Document> documents)
    {
        var pages = documents.Where(d => d.Format == SourceFormat.Html).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var shingles = pages.ToDictionary(d => d.Id, d => NearDuplicates.Shingles(PlainText(d), ShingleSize));
        List<DuplicatePair> duplicates = [], nearMisses = [];
        for (var i = 0; i < pages.Count; i++)
        {
            for (var j = i + 1; j < pages.Count; j++)
            {
                var (a, b) = (pages[i], pages[j]);
                if (a.ContentHash == b.ContentHash)
                {
                    duplicates.Add(new(a.Id, b.Id, 1.0, "wiki.duplicate"));
                    continue;
                }
                var jaccard = NearDuplicates.Jaccard(shingles[a.Id], shingles[b.Id]);
                if (jaccard >= Threshold) duplicates.Add(new(a.Id, b.Id, jaccard, "wiki.near-duplicate"));
                else if (jaccard >= NearMissFloor) nearMisses.Add(new(a.Id, b.Id, jaccard, "wiki.near-miss"));
            }
        }
        return (duplicates, nearMisses);
    }

    // After cleaning, a normalized line found on more than half the wiki pages is probably navigation the selectors missed.
    private static List<string> FlagBoilerplate(List<Document> documents, Dictionary<string, List<ParseWarning>> warnings)
    {
        var pages = documents.Where(d => d.Format == SourceFormat.Html).ToList();
        if (pages.Count < 3) return [];
        var linesByPage = pages.ToDictionary(d => d.Id, d => d.Sections.SelectMany(s => s.Blocks)
            .SelectMany(b => b.Text.Split('\n'))
            .Select(l => l.Trim().ToLowerInvariant())
            .Where(l => l.Length > 0)
            .ToHashSet(StringComparer.Ordinal));
        var suspects = linesByPage.Values.SelectMany(l => l)
            .GroupBy(l => l, StringComparer.Ordinal)
            .Where(g => g.Count() > pages.Count / 2.0)
            .Select(g => g.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var (id, lines) in linesByPage)
            foreach (var line in suspects.Where(lines.Contains))
                warnings[id].Add(new("html.boilerplate.suspect", $"Line repeated on most pages ({line.Length} characters)"));
        return suspects;
    }
}
