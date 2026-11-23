// Chapter 1 lab: inventory atlas-corpus v1.0 by type, format and ACL group.
//   dotnet run --project chapters/Chapter01-Why-Vector-Search-Isnt-Enough -- inventory
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter01;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["inventory"] = new HashSet<string> { "corpus" },
};

try
{
    var parsed = LabArgs.Parse(args, commands);
    if (parsed.HelpRequested)
    {
        PrintHelp();
        return 0;
    }

    var corpus = LabPaths.Corpus(parsed.Single("corpus"));
    var report = CorpusInventory.Take(corpus);
    Print(report, corpus);
    return report.MissingFromAcl.Count == 0 && report.UnknownFiles.Count == 0 ? 0 : 1;
}
catch (LabUsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    PrintHelp();
    return 2;
}

static void PrintHelp()
{
    Console.WriteLine("""
        Chapter 1 lab: corpus inventory

        Commands:
          inventory [--corpus <folder>]   Count documents by type, format and ACL group.
                                          --corpus defaults to corpus/atlas-corpus-v1.0 (relative to the repository root).
        """);
}

static void Print(InventoryReport report, string corpus)
{
    Console.WriteLine($"Corpus: {Path.GetRelativePath(LabPaths.RepositoryRoot, corpus).Replace('\\', '/')}");
    Console.WriteLine($"Documents: {report.Total}");
    Section("By type", report.ByType);
    Section("By format", report.ByFormat);
    Section("By ACL group", report.ByAclGroup);
    Section("Postmortems by format", report.PostmortemsByFormat);
    Console.WriteLine($"  2025 postmortems: {report.Postmortems2025}");
    Section("Handoff notes by format", report.HandoffNotesByFormat);

    if (report.MissingFromAcl.Count > 0)
        Console.WriteLine($"\nNot in acl.json (treat as restricted): {string.Join(", ", report.MissingFromAcl)}");
    if (report.UnknownFiles.Count > 0)
        Console.WriteLine($"\nFiles the inventory doesn't recognize: {string.Join(", ", report.UnknownFiles)}");

    Console.WriteLine();
    Console.WriteLine("Compare with Table 1.1. The full atlas-corpus v1.0 has 312 documents; the companion repository");
    Console.WriteLine("ships a smaller sample (see corpus/README.md), so its totals are smaller than the book's.");
}

static void Section(string title, IReadOnlyDictionary<string, int> counts)
{
    Console.WriteLine();
    Console.WriteLine(title);
    foreach (var (key, count) in counts)
        Console.WriteLine($"  {key,-24} {count,5}");
}
