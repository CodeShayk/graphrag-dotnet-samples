// Generates the binary sample documents of atlas-corpus v1.0 (Word runbooks and PDF postmortems and contracts)
// from the plain-text sources in Sources/. The Markdown, HTML and plain-text documents are written by hand and
// live directly in corpus/atlas-corpus-v1.0.
//
// Usage (from the repository root):
//   dotnet run --project tools/CorpusGenerator [-- --out corpus/atlas-corpus-v1.0]
//
// Source format, one element per line:
//   # text / ## text      heading level 1 / 2
//   | a | b | c |         table row; the first row of a table is its header; a cell "^" continues the cell above (vMerge)
//   @header / @header2    (PDF) repeated page header lines
//   @pagebreak            (PDF) start a new page; a table that continues repeats its header row
//   @columns/@endcolumns  (PDF) lay the paragraphs between them out in two text columns
//   !headingstyle Id      (Word) custom style id for level-1 headings, based on Heading1
//   anything else         a paragraph
using CorpusGenerator;

var outDir = args.Length == 2 && args[0] == "--out" ? Path.GetFullPath(args[1]) : FindCorpus();
var sourceRoot = Path.Combine(AppContext.BaseDirectory, "Sources");

foreach (var file in Directory.GetFiles(Path.Combine(sourceRoot, "runbooks"), "*.txt").Order(StringComparer.Ordinal))
{
    var target = Path.Combine(outDir, "runbooks", Path.GetFileNameWithoutExtension(file) + ".docx");
    WordWriter.Write(File.ReadAllLines(file), target);
    Console.WriteLine($"wrote {Path.GetRelativePath(outDir, target)}");
}

foreach (var folder in new[] { "postmortems", "contracts" })
{
    foreach (var file in Directory.GetFiles(Path.Combine(sourceRoot, folder), "*.txt").Order(StringComparer.Ordinal))
    {
        var target = Path.Combine(outDir, folder, Path.GetFileNameWithoutExtension(file) + ".pdf");
        PdfWriter.Write(File.ReadAllLines(file), target);
        Console.WriteLine($"wrote {Path.GetRelativePath(outDir, target)}");
    }
}

static string FindCorpus()
{
    for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "GraphRagInAction.sln")))
            return Path.Combine(dir.FullName, "corpus", "atlas-corpus-v1.0");
    }
    throw new InvalidOperationException("Run from inside the repository or pass --out <corpus folder>.");
}
