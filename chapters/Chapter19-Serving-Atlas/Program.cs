// Chapter 19 lab: a streaming client for the ask endpoints, and the cancellation lab (Listing 19.9).
//   dotnet run --project src/Contoso.Atlas.AppHost
//   dotnet run --project chapters/Chapter19-Serving-Atlas -- stream --question q1 --cancel-after 5s
//   dotnet run --project chapters/Chapter19-Serving-Atlas -- stream --question q2 --mode global --cancel-after 5s --ignore-cancellation
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter19;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["stream"] = new HashSet<string> { "question", "mode", "cancel-after", "ignore-cancellation" },
};
var flags = new HashSet<string> { "ignore-cancellation" };

LabArgs parsed;
TimeSpan? cancelAfter;
string? mode;
try
{
    parsed = LabArgs.Parse(args, commands, flags);
    if (parsed.Command == "stream") parsed.Required("question");
    cancelAfter = parsed.Single("cancel-after") is { } after ? StreamLab.ParseDuration(after) : null;
    mode = parsed.Single("mode");
    if (mode is not null && !AskModes.IsKnown(mode))
        throw new LabUsageException($"--mode must be one of {string.Join(", ", AskModes.All)}.");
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
var (api, user) = StreamLab.Settings();                                          // default: tomas, an operator holding both groups
var (_, question) = LabQuestions.Resolve(parsed.Required("question"));
return await StreamLab.StreamAsync(api, user, question, mode, cancelAfter, parsed.Flag("ignore-cancellation"), cts.Token);

static void PrintHelp() => Console.WriteLine("""
    Chapter 19 lab: stream, cancel and trace

    Start the service first: dotnet run --project src/Contoso.Atlas.AppHost (set Atlas__Indexing__CachePath to an empty
    folder in that terminal before timing anything). The lab posts to the API at Chapter19__ApiUrl
    (default http://localhost:5280, the API's launch profile) as the test user Chapter19__User (default tomas, an operator).

    Commands:
      stream --question q1|"free text" [--mode vector|local|global|drift] [--cancel-after 5s] [--ignore-cancellation]
          POST /api/ask (or /api/ask/{mode}) and print each server-sent event as it arrives: route, sentence, cached,
          done, refusal or declined, with the time since the request and the time to the first sentence.
          --cancel-after aborts the request (the connection closes, as when a tab closes). --ignore-cancellation asks a
          Development API to run global search's map calls with CancellationToken.None, reproducing Figure 19.2's red path.
    """);
