// Chapter 12 lab: one level of community reports, their citation check, and a scan for the injected claim.
//   dotnet run --project chapters/Chapter12-Community-Reports -- reports --level 1
//   dotnet run --project chapters/Chapter12-Community-Reports -- check-citations --level 1
//   dotnet run --project chapters/Chapter12-Community-Reports -- scan --all-levels
using System.Reflection;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter12;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var commands = new Dictionary<string, IReadOnlySet<string>>
{
    ["reports"] = new HashSet<string> { "level" },
    ["check-citations"] = new HashSet<string> { "level" },
    ["scan"] = new HashSet<string> { "all-levels" },
};

LabArgs parsed;
try
{
    parsed = LabArgs.Parse(args, commands, flags: new HashSet<string> { "all-levels" });
    if (parsed.Command == "scan" && !parsed.Flag("all-levels"))
        throw new LabUsageException("scan reads every stored report: run it as `scan --all-levels`.");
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

var builder = Host.CreateApplicationBuilder([]);
builder.Configuration.AddUserSecrets(Assembly.GetExecutingAssembly(), optional: true);   // the Indexer's secrets id
builder.Services.AddOptions<AtlasOptions>().Bind(builder.Configuration.GetSection(AtlasOptions.SectionName));
builder.Services.AddAtlasLlm(builder.Configuration);                    // the keyed "extraction" client and the embedder
builder.Services.AddAtlasGraphStore(builder.Configuration);
builder.Services.AddAtlasEmbeddings(builder.Configuration);
builder.Services.AddSingleton<IReportQuarantine>(sp => new FileReportQuarantine(ReportsLab.QuarantinePath, sp.GetRequiredService<ReportRunLog>()));
builder.Services.AddAtlasReports(builder.Configuration, LabPaths.PromptsDirectory);

IHost host;
try
{
    host = builder.Build();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
using (host)
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    var storage = host.Services.GetRequiredService<IOptions<StorageOptions>>();
    try
    {
        return parsed.Command switch
        {
            "reports" => await ReportsLab.ReportsAsync(host.Services, parsed.CountOrDefault("level", 1), cts.Token),
            "check-citations" => await ReportsLab.CheckCitationsAsync(host.Services, parsed.CountOrDefault("level", 1), cts.Token),
            _ => await ReportsLab.ScanAsync(host.Services, cts.Token),
        };
    }
    catch (LabUsageException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
    catch (OptionsValidationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Console.Error.WriteLine("Set Atlas__Llm__extraction__Digest to the first 12 hex characters of the FROM blob in " +
                                "`ollama show --modelfile atlas-qwen3-8k` (Chapter 3), and the storage secrets from Chapter 9.");
        return 2;
    }
    catch (Exception ex) when (LabStorage.Explain(ex, storage.Value) is { } message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}

static void PrintHelp() => Console.WriteLine("""
    Chapter 12 lab: community reports

    Reads the hierarchy Chapter 11 stored (run `cluster --seed 42` last), on the backend in Atlas:Storage:Provider.
    reports needs Ollama with atlas-qwen3-8k (Atlas__Llm__extraction__Digest set) and nomic-embed-text
    (Atlas__Embedding__Digest set); check-citations and scan need only the store.

    Commands:
      reports --level L
          Write a report for every community at level L and every leaf above it (unsplit roots), generating the
          descendants a parent needs first, finest level up, two at a time, each fitted to the context budget from
          Table 12.2 (Chapter12:TokenizerRatio and Chapter12:TemplateTokens in appsettings.json). A structural failure
          retries once at three-quarters of the budget, then quarantines the community. Stores each level, embeds the
          shortened reports, and writes captures/report-calls-level-L.jsonl (wall-clock time, InputTokenCount,
          OutputTokenCount, probe verdict, trimmed, substitutions, outcome), captures/citations-level-L.json and
          captures/report-quarantine.jsonl.
      check-citations --level L
          Reload the stored reports for that level, confirm every relationship and text-unit id they cite exists in the
          store, and print the kept, unsupplied, entity-cited and dropped totals from the last reports run.
      scan --all-levels
          Search every stored report for the WIKI-0457 payload (taken from the corpus), and list findings that pair
          Northwind Telematics with carrier onboarding, each with its community and level.
    """);
