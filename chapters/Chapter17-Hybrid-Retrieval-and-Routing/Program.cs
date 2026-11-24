// Chapter 17 lab: the keyword index, routing, fusion, the citation gate and text-to-query (Listing 17.11).
//   dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- fulltext --ensure
//   dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- route --all
//   dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- keyword --query "ADR-0051"
//   dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- ask --question "What did ADR-0051 change in how we call vendors?"
using Contoso.Atlas.Core.Search.Query;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter17;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["fulltext"] = new HashSet<string> { "ensure" },
    ["route"] = new HashSet<string> { "all", "question" },
    ["keyword"] = new HashSet<string> { "query" },
    ["ask"] = new HashSet<string> { "question" },
    ["query"] = new HashSet<string> { "question" },
};
var flags = new HashSet<string> { "ensure", "all" };

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, flags);
    switch (parsed.Command)
    {
        case "fulltext" when !parsed.Flag("ensure"): throw new LabUsageException("fulltext needs --ensure.");
        case "route" when !parsed.Flag("all") && parsed.Single("question") is null: throw new LabUsageException("route needs --all or --question.");
        case "keyword": parsed.Required("query"); break;
        case "ask" or "query": parsed.Required("question"); break;
    }
}
catch (LabUsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    PrintHelp();
    return 2;
}
if (parsed.HelpRequested || parsed.Command is null)
{
    PrintHelp();
    return 0;
}

var builder = LabAsk.CreateBuilder();
if (parsed.Command == "query") builder.Services.AddAtlasTextToQuery(builder.Configuration, LabPaths.PromptsDirectory);

return await LabAsk.RunAsync(builder, (services, ct) => parsed.Command switch
{
    "fulltext" => RouteLab.FullTextAsync(services, ct),
    "route" => RouteLab.RouteAsync(services, parsed.Flag("all") ? LabQuestions.All : [LabQuestions.Resolve(parsed.Required("question"))], ct),
    "keyword" => RouteLab.KeywordAsync(services, parsed.Required("query"), ct),
    "ask" => RouteLab.AskAsync(services, parsed.Required("question"), ct),
    "query" => RouteLab.QueryAsync(services, parsed.Required("question"), ct),
    _ => Task.FromResult(2),
});

static void PrintHelp() => Console.WriteLine("""
    Chapter 17 lab: hybrid retrieval, routing and answer quality

    Reads the index Chapter 13 built. route, ask and query need Ollama with atlas-qwen3-16k and nomic-embed-text
    (digests set); every command needs the graph store (Neo4j or PostgreSQL, secrets from Chapter 9). Runs as an
    operator holding eng-all and fin-eng-restricted.

    Commands:
      fulltext --ensure
          Run the schema step, which creates the full-text index: text_unit_text on Neo4j (Listing 17.1), the
          generated tsvector column and its GIN index on PostgreSQL (Listing 17.3).
      route --all | --question q1|"free text"
          Route the seven signature questions (or one): mode, question type, rule or classifier, reason, and whether
          identifiers are pinned, compared with Table 17.1. Questions no rule matches call router@v1. Writes
          captures/route.json.
      keyword --query "text"
          The keyword leg alone: the identifiers and terms it extracts, the query string the store receives and the
          text units it returns (up to Atlas:Search:Hybrid:CandidatesPerLeg) in the operator scope.
      ask --question q1|"free text"
          POST /api/ask in process: the route, the fused trace (pinned units and per-leg ranks), the answer after the
          citation gate, its sources, seeds, searched documents and the gate counters. Writes captures/ask-<id>.json.
      query --question "text"
          The operator text-to-query tool. On PostgreSQL text-to-sql@v1 writes SQL that runs under QueryGuard on the
          read-only atlas_query role (Atlas:Storage:PostgreSql:QueryConnectionString, Listing 17.7); on Neo4j
          template-select@v1 picks a fixed template (Example 17.1). Prints the rows and whether they were truncated.
    """);
