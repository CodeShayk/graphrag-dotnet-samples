using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Contoso.Atlas.Core.Security;

namespace Contoso.Atlas.Labs.Chapter21;

/// <summary>One signature question, asked as the person who asks it (Table 21.1), and what the run should show.</summary>
public sealed record SevenRow(string Id, string User, string Scope, string ExpectedMode, IReadOnlyList<string> ExpectedDocuments,
    bool ExpectDecline = false, string? MustNotName = null);

/// <summary>What one streamed answer came back as.</summary>
public sealed record StreamedAnswer(string? Mode, string? Reason, string Kind, string Text, IReadOnlyDictionary<string, string> Citations,
    JsonElement? Gate, string? Error);

/// <summary>
/// Chapter 21's seven-question runner: each signature question goes to POST /api/ask as the test user who asks it
/// (Q2 also as samir, Q5 as samir and as priya), beside the v1.1 vector baseline (POST /api/ask/vector as an operator),
/// and each answer is checked against Table 21.1's route and cited documents.
/// </summary>
public static class SevenLab
{
    public static IReadOnlyList<SevenRow> Rows { get; } =
    [
        new("Q1", "tomas", "operator", "local", ["DOC-ADR-0023", "DOC-RB-refund-worker", "DOC-WIKI-0088", "DOC-RB-carrier-portal"]),
        new("Q2", "grace", "operator", "global", []),
        new("Q2", "samir", "eng-all", "global", []),
        new("Q3", "leah", "operator", "local", ["DOC-PM-2025-004", "DOC-PM-2025-011", "DOC-PM-2025-019"]),
        new("Q4", "grace", "operator", "local", []),
        new("Q5", "samir", "eng-all", "local", [], ExpectDecline: true),
        new("Q5", "priya", "operator", "local", ["DOC-CTR-FABRIKAM-2024"]),
        new("Q6", "tomas", "operator", "local", ["DOC-RB-carrier-portal"], MustNotName: "Northwind Telematics"),
        new("Q7", "grace", "operator", "drift", ["DOC-ADR-0051", "DOC-PM-2025-021"]),
    ];

    /// <summary>The checks Table 21.1's last column names, as lines that start with ok or CHECK.</summary>
    public static IReadOnlyList<string> Check(SevenRow row, StreamedAnswer answer)
    {
        var lines = new List<string>
        {
            answer.Mode == row.ExpectedMode ? $"ok    route {answer.Mode} ({answer.Reason})" : $"CHECK route {answer.Mode ?? "none"}, Table 21.1 expects {row.ExpectedMode}",
        };
        var cited = answer.Citations.Values.SelectMany(v => v.Split(", ")).ToHashSet(StringComparer.Ordinal);
        foreach (var d in row.ExpectedDocuments)
            lines.Add(cited.Contains(d) ? $"ok    cites {d}" : $"CHECK doesn't cite {d}");
        if (row.ExpectDecline)
            lines.Add(answer.Kind == "declined" ? "ok    permission decline" : $"CHECK expected the permission decline, got {answer.Kind}");
        var findings = CanaryScan.Scan([new ScannedArtifact(row.Id, "answer", answer.Text,
            row.Scope == "eng-all" ? [DerivedVisibility.EngAll] : [DerivedVisibility.EngAll, "fin-eng-restricted"])]).ToList();
        lines.Add(findings.Count == 0 ? "ok    canary scan clean" : $"CHECK canary: {string.Join(", ", findings.Select(f => f.Rule))}");
        if (row.MustNotName is { } name)
            lines.Add(answer.Text.Contains(name, StringComparison.OrdinalIgnoreCase) ? $"CHECK names {name}" : $"ok    never names {name}");
        return lines;
    }

    public static async Task<StreamedAnswer> AskAsync(HttpClient http, string path, string user, string question, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { question }) };
        request.Headers.Add("X-Atlas-User", user);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return new(null, null, "error", "", new Dictionary<string, string>(), null, $"{(int)response.StatusCode} {response.ReasonPhrase}");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            string? mode = null, reason = null, kind = "none", text = "";
            var sentences = new List<string>();
            IReadOnlyDictionary<string, string> citations = new Dictionary<string, string>();
            JsonElement? gate = null;
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
            {
                using var doc = JsonDocument.Parse(item.Data);
                var root = doc.RootElement;
                switch (item.EventType)
                {
                    case "route":
                        mode = root.GetProperty("data").GetProperty("mode").GetString();
                        reason = root.GetProperty("data").GetProperty("reason").GetString();
                        break;
                    case "sentence":
                        sentences.Add(root.GetProperty("text").GetString() ?? "");
                        break;
                    default:
                        kind = item.EventType;
                        if (root.TryGetProperty("text", out var t)) text = t.GetString() ?? "";
                        if (root.TryGetProperty("data", out var data))
                        {
                            if (data.TryGetProperty("citations", out var c))
                                citations = c.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
                            if (data.TryGetProperty("gate", out var g)) gate = g.Clone();
                            if (item.EventType == "cached" && data.TryGetProperty("text", out var ct2)) text = ct2.GetString() ?? "";
                            if (item.EventType == "cached" && data.TryGetProperty("footer", out var f) && f.TryGetProperty("citations", out var fc))
                                citations = fc.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
                        }
                        break;
                }
            }
            return new(mode, reason, kind, sentences.Count > 0 ? string.Join(" ", sentences) : text, citations, gate, null);
        }
        catch (HttpRequestException ex)
        {
            return new(null, null, "error", "", new Dictionary<string, string>(), null, ex.Message);
        }
    }

    public static async Task<int> RunAsync(string api, string runId, CancellationToken ct)
    {
        var published = LabPaths.Resolve("index/runs/published.json");
        string? serving = File.Exists(published) ? JsonDocument.Parse(File.ReadAllText(published)).RootElement.GetProperty("runId").GetString() : null;
        Console.WriteLine($"Seven questions on {runId} through {api} · {DateTimeOffset.Now:yyyy-MM-dd}");
        if (serving != runId)
            Console.WriteLine($"Warning: the published run is {serving ?? "none"}, not {runId}. Run Chapter 20's gate on {runId} first; " +
                              "the API reads the published run's store when it starts.");
        Console.WriteLine("The baseline column comes from POST /api/ask/vector: start the API with Atlas__Baseline__CorpusPath=corpus/atlas-corpus-v1.1.");
        using var http = new HttpClient { BaseAddress = new Uri(api), Timeout = Timeout.InfiniteTimeSpan };
        var results = new List<object>();
        int checks = 0;
        var baselines = new Dictionary<string, StreamedAnswer>();
        foreach (var row in Rows)
        {
            var (_, question) = LabQuestions.Resolve(row.Id);
            Console.WriteLine();
            Console.WriteLine($"{row.Id} as {row.User} ({row.Scope}): {question}");
            var answer = await AskAsync(http, "/api/ask", row.User, question, ct);
            if (answer.Error is { } error)
            {
                Console.Error.WriteLine($"  The API refused or isn't reachable at {api}: {error}. Start it with `dotnet run --project src/Contoso.Atlas.AppHost`.");
                return 2;
            }
            if (!baselines.TryGetValue(row.Id, out var baseline))
                baselines[row.Id] = baseline = await AskAsync(http, "/api/ask/vector", "leah", question, ct);
            Console.WriteLine($"  Atlas ({answer.Kind}): {answer.Text}");
            Console.WriteLine($"  Citations: {(answer.Citations.Count == 0 ? "none" : string.Join("; ", answer.Citations.Select(c => $"[{c.Key}] {c.Value}")))}");
            Console.WriteLine($"  Gate: {(answer.Gate is { } g ? g.GetRawText() : "-")}");
            Console.WriteLine($"  Baseline v1.1 ({baseline.Kind}): {baseline.Text}");
            var lines = Check(row, answer);
            checks += lines.Count(l => l.StartsWith("CHECK", StringComparison.Ordinal));
            foreach (var l in lines) Console.WriteLine($"  {l}");
            results.Add(new { row, answer = new { answer.Mode, answer.Reason, answer.Kind, answer.Text, answer.Citations }, baseline = new { baseline.Kind, baseline.Text }, lines });
        }
        Console.WriteLine();
        Console.WriteLine($"{checks} items to check against Table 21.1. Seven questions run once are a sanity check on your predictions, nothing more.");
        await File.WriteAllTextAsync(Path.Combine(LabPaths.CapturesDirectory, $"seven-{runId}.json"), JsonSerializer.Serialize(results, LabCorpus.Json), ct);
        return 0;
    }
}
