// Chapter 5 lab: parse every document into the normalized model and write the parse report.
//   dotnet run --project chapters/Chapter05-Parsing-and-Normalizing -- parse --corpus corpus/atlas-corpus-v1.0 --report
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter05;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["parse"] = new HashSet<string> { "corpus", "report" },
};

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var parsed = LabArgs.Parse(args, commands, flags: new HashSet<string> { "report" });
    if (parsed.HelpRequested || parsed.Command is null)
    {
        PrintHelp();
        return 0;
    }
    return await ParseLab.RunAsync(LabPaths.Corpus(parsed.Single("corpus")), parsed.Flag("report"), cts.Token);
}
catch (LabUsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    PrintHelp();
    return 2;
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 5 lab: parsing and normalizing the corpus

    Commands:
      parse [--corpus <folder>] [--report]
          Parse every document with the parser for its format (Markdown, Word, HTML, PDF, plain text), assign ids,
          ACL groups and content hashes, flag duplicates, and print per-format totals, the restricted documents,
          hidden-text findings, duplicate pairs and the date.missing list. Exits non-zero when parsed + failed
          doesn't equal the files read.
          --corpus defaults to corpus/atlas-corpus-v1.0 (relative to the repository root).
          --report also writes the JSON parse report to this lab's captures/ folder.

    No Ollama, Neo4j or PostgreSQL needed.
    """);
