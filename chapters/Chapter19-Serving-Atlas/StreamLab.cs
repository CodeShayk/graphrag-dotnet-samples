using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;

namespace Contoso.Atlas.Labs.Chapter19;

/// <summary>
/// The streaming client for the ask endpoints (Section 19.5): it posts a question, prints each server-sent event as it
/// arrives with its time since the request, and can abort the request after --cancel-after, which closes the
/// connection the way a browser tab does.
/// </summary>
public static class StreamLab
{
    public const string DefaultApi = "http://localhost:5280";

    /// <summary>"5s", "500ms", "2m" or a bare number of seconds.</summary>
    public static TimeSpan ParseDuration(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        (string number, double scale) = v.EndsWith("ms", StringComparison.Ordinal) ? (v[..^2], 0.001)
            : v.EndsWith('s') ? (v[..^1], 1.0)
            : v.EndsWith('m') ? (v[..^1], 60.0)
            : (v, 1.0);
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n > 0
            ? TimeSpan.FromSeconds(n * scale) : throw new LabUsageException($"--cancel-after needs a duration such as 5s or 500ms, not '{value}'.");
    }

    /// <summary>Chapter19:ApiUrl and Chapter19:User from the lab's appsettings.json, overridden by Chapter19__ApiUrl and Chapter19__User.</summary>
    public static (string Api, string User) Settings()
    {
        string api = DefaultApi, user = "tomas";
        var file = System.IO.Path.Combine(LabPaths.LabDirectory, "appsettings.json");
        if (File.Exists(file))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.TryGetProperty("Chapter19", out var c))
            {
                if (c.TryGetProperty("ApiUrl", out var a) && a.GetString() is { Length: > 0 } av) api = av;
                if (c.TryGetProperty("User", out var u) && u.GetString() is { Length: > 0 } uv) user = uv;
            }
        }
        return (Environment.GetEnvironmentVariable("Chapter19__ApiUrl") ?? api, Environment.GetEnvironmentVariable("Chapter19__User") ?? user);
    }

    public static string Path(string? mode) => mode is null ? "/api/ask" : $"/api/ask/{mode}";

    /// <summary>One event as the lab prints it: its kind, and the sentence or a compact form of its data.</summary>
    public static string Describe(SseItem<string> item)
    {
        try
        {
            using var doc = JsonDocument.Parse(item.Data);
            var root = doc.RootElement;
            if (root.TryGetProperty("text", out var text)) return $"{item.EventType}: {text.GetString()}";
            if (root.TryGetProperty("data", out var data)) return $"{item.EventType}: {data.GetRawText()}";
        }
        catch (JsonException) { }
        return $"{item.EventType}: {item.Data}";
    }

    public static async Task<int> StreamAsync(string apiUrl, string user, string question, string? mode, TimeSpan? cancelAfter,
        bool ignoreCancellation, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri(apiUrl), Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, Path(mode)) { Content = JsonContent.Create(new { question }) };
        request.Headers.Add("X-Atlas-User", user);
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (ignoreCancellation) request.Headers.Add("X-Atlas-Ignore-Cancellation", "true");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (cancelAfter is { } after) cancel.CancelAfter(after);
        var clock = Stopwatch.StartNew();
        double? firstSentence = null;
        Console.WriteLine($"POST {apiUrl}{Path(mode)} as {user}{(ignoreCancellation ? " (map calls ignore cancellation)" : "")}: {question}");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) { Console.WriteLine("429: the ask limiter's queue is full."); return 1; }
            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"{(int)response.StatusCode} {response.ReasonPhrase}: {await response.Content.ReadAsStringAsync(cancel.Token)}");
                return 1;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancel.Token);
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(cancel.Token))
            {
                if (item.EventType == "sentence") firstSentence ??= clock.Elapsed.TotalSeconds;
                Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:F1} s] {Describe(item)}");
            }
            Console.WriteLine($"Completed in {clock.Elapsed.TotalSeconds:F1} s; first sentence at {(firstSentence is { } f ? $"{f:F1} s" : "none")}.");
            return 0;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            Console.WriteLine($"Cancelled after {clock.Elapsed.TotalSeconds:F1} s: the client closed the connection.");
            Console.WriteLine("Check: the answering span ends cancelled with no output-token count; GPU utilization drops within moments; " +
                              "the Ollama log shows the request ending without a completed generation. Don't use `ollama ps` as evidence.");
            if (ignoreCancellation)
                Console.WriteLine("With --ignore-cancellation the global map spans keep running after the client has gone (Figure 19.2's red path).");
            return 0;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"The API isn't reachable at {apiUrl} ({ex.Message}). Start it with `dotnet run --project src/Contoso.Atlas.AppHost` " +
                                    "and set Chapter19__ApiUrl to the API's address from the Aspire dashboard if it differs.");
            return 2;
        }
    }
}
