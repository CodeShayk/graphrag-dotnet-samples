using System.Globalization;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Labs.Chapter04;

/// <summary>The lab's two commands: cache and swap.</summary>
public static class ClientsLab
{
    private const string LabUnit =
        "RefundWorker settles customer refunds and carrier payouts. It calls Fabrikam Payments directly for refunds " +
        "and payouts, and Finance Engineering owns it; the tech lead is Priya Raman.";

    private static readonly Dictionary<string, IReadOnlySet<string>> Commands = new()
    {
        ["cache"] = new HashSet<string>(),
        ["swap"] = new HashSet<string>(),
    };

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken ct)
    {
        try
        {
            var parsed = LabArgs.Parse(args, Commands);
            if (parsed.HelpRequested || parsed.Command is null)
            {
                PrintHelp();
                return 0;
            }
            return parsed.Command == "cache" ? await CacheAsync(services, ct) : await SwapAsync(services, ct);
        }
        catch (LabUsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            PrintHelp();
            return 2;
        }
    }

    private static void PrintHelp() => Console.WriteLine("""
        Chapter 4 lab: provider-agnostic clients

        Commands:
          cache   Send the same structured extraction request through the "extraction" client twice, then once more
                  with the prompt version line changed from lab@v1 to lab@v2, and print how many calls reached the
                  model after each (expected 1, 1, 2).
          swap    Ask the "answering" client one question and print the model that answered. Point it at another
                  model by configuration alone: Atlas__Models__AnsweringModel and Atlas__Llm__answering__Digest.

        Both need Ollama with the configured models and each Atlas:Llm:<key>:Digest set.
        """);

    private static async Task<int> CacheAsync(IServiceProvider services, CancellationToken ct)
    {
        var settings = Settings(services, "extraction");
        await EnsureModelAsync(services, settings.Model, ct);

        var chat = services.GetRequiredKeyedService<IChatClient>("extraction");
        var counter = services.GetRequiredService<ModelCallCounter>();

        foreach (var (step, version) in new[] { ("first call", "lab@v1"), ("repeat", "lab@v1"), ("version bump", "lab@v2") })
        {
            ChatResponse<ExtractionResult> response = await chat.GetResponseAsync<ExtractionResult>(Messages(version), cancellationToken: ct);
            var summary = response.TryGetResult(out var result)
                ? $"{result.Entities.Count} entities, {result.Relationships.Count} relationships, {result.Validate().Count} validation errors"
                : "reply did not match the schema";
            Console.WriteLine($"{step,-13} prompt: {version}  model calls so far: {counter.ChatCalls}  ({summary})");
        }

        Console.WriteLine($"Expected 1, 1, 2. While it runs, `ollama ps` should list {settings.Model} with CONTEXT {settings.NumCtx}.");
        return 0;
    }

    private static async Task<int> SwapAsync(IServiceProvider services, CancellationToken ct)
    {
        var settings = Settings(services, "answering");
        await EnsureModelAsync(services, settings.Model, ct);

        var chat = services.GetRequiredKeyedService<IChatClient>("answering");
        var response = await chat.GetResponseAsync(
            [new(ChatRole.User, "In one sentence, what is an incident postmortem for?")], cancellationToken: ct);

        Console.WriteLine($"configured model: {settings.Model} (digest {settings.Digest}, num_ctx {settings.NumCtx}, provider {settings.Provider})");
        Console.WriteLine($"answered by:      {response.ModelId ?? "(not reported)"}");
        Console.WriteLine($"answer:           {response.Text}");
        Console.WriteLine($"tokens:           {response.Usage?.InputTokenCount?.ToString(CultureInfo.InvariantCulture) ?? "-"} in, {response.Usage?.OutputTokenCount?.ToString(CultureInfo.InvariantCulture) ?? "-"} out");

        if (settings.Provider == "Ollama")
        {
            using var server = new OllamaServer(Endpoint(services));
            var loaded = await server.GetLoadedContextAsync(settings.Model, ct);
            Console.WriteLine($"loaded context:   {loaded?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} (compare with `ollama ps`; on a bare tag, {settings.NumCtx} proves num_ctx travelled through ChatOptions)");
        }
        return 0;
    }

    private static List<ChatMessage> Messages(string promptVersion) =>
    [
        new(ChatRole.System,
            $"prompt: {promptVersion}\n" +
            "Extract the entities and relationships in the excerpt as JSON. Entity types: SERVICE, TEAM, PERSON, VENDOR, " +
            "INCIDENT, DECISION, TECHNOLOGY. Every relationship's source and target must be entities you listed. " +
            "Strength is an integer from 1 to 10."),
        new(ChatRole.User, LabUnit),
    ];

    private static async Task EnsureModelAsync(IServiceProvider services, string model, CancellationToken ct)
    {
        using var server = new OllamaServer(Endpoint(services));
        await server.EnsureReachableAsync(ct);
        await server.EnsureModelInstalledAsync(model, ct);
    }

    private static Uri Endpoint(IServiceProvider services) =>
        new(services.GetRequiredService<IConfiguration>()["Atlas:Ollama:Endpoint"] ?? "http://localhost:11434");

    private static LlmClientSettings Settings(IServiceProvider services, string key) =>
        services.GetRequiredService<IOptionsMonitor<LlmClientSettings>>().Get(key);
}
