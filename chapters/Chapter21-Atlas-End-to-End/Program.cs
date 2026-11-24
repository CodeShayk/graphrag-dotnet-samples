// Chapter 21 lab: the seven signature questions through the finished service, beside the v1.1 baseline (Listing 21.1).
//   dotnet run --project chapters/Chapter21-Atlas-End-to-End -- seven --run atlas-index-r4
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter21;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["seven"] = new HashSet<string> { "run" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands);
    if (parsed.Command == "seven") parsed.Required("run");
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

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var api = Environment.GetEnvironmentVariable("Chapter21__ApiUrl") ?? "http://localhost:5280";
return await SevenLab.RunAsync(api, parsed.Required("run"), cts.Token);

static void PrintHelp() => Console.WriteLine("""
    Chapter 21 lab: Atlas end to end

    Run Listing 21.1's update and gate first (atlas-index-r4 published), then start the service
    (dotnet run --project src/Contoso.Atlas.AppHost) with Atlas__Baseline__CorpusPath=corpus/atlas-corpus-v1.1 so the
    vector baseline is rebuilt on v1.1. The lab posts to Chapter21__ApiUrl (default http://localhost:5280).

    Commands:
      seven --run atlas-index-r4
          Sends each signature question to POST /api/ask as the test user who asks it (Q1 and Q6 tomas, Q2 grace and
          samir, Q3 leah, Q4 and Q7 grace, Q5 samir and priya) and prints the route, the answer, the resolved
          citations and the citation-gate counters beside the v1.1 baseline answer (POST /api/ask/vector), then the
          checks from Table 21.1's last column. Warns when the published run isn't the one named. Writes
          captures/seven-<run>.json.
    """);
