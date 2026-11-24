using System.Security.Cryptography;
using System.Text;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Indexer.Pipeline;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Api;

/// <summary>Listing 19.8: the answer cache key. Every field prevents one way of serving the wrong answer (Table 19.2).</summary>
public static class AnswerCacheKey
{
    public static string For(string question, AccessScope scope, string mode,
        string indexRunId, string modelDigest, string promptVersion)
    {
        var normalized = string.Join(' ', question.Trim().ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var material = string.Join('\n', "atlas-answer@v1", normalized,
            string.Join(',', scope.Groups.Order(StringComparer.Ordinal)),
            mode, indexRunId, modelDigest, promptVersion);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    /// <summary>The answer prompt each mode ends with; an edited prompt gets a new version and misses the cache.</summary>
    public static string PromptVersion(string mode) => mode switch
    {
        AskModes.Vector => "baseline-answer@v1",
        AskModes.Local => "local-answer@v1",
        AskModes.Global => "global-reduce@v1",
        AskModes.Drift => "drift-reduce@v1",
        _ => "unknown",
    };
}

/// <summary>The run whose index answers questions: the newest completed run (Chapter 19), the published one from Chapter 20.</summary>
public interface IServingRun
{
    Task<string> CurrentRunIdAsync(CancellationToken ct);
}

public sealed class LatestCompletedRun(IndexRunStore runs) : IServingRun
{
    public async Task<string> CurrentRunIdAsync(CancellationToken ct) => await runs.LatestCompletedRunIdAsync(ct) ?? "none";
}

/// <summary>
/// Chapter 20: the published run (index/runs/published.json) serves; until anything is published, the newest
/// completed run. When the published run changes, the answer cache is cleared: its run-keyed entries are unreachable.
/// </summary>
public sealed class PublishedServingRun(PublishStep publish, IndexRunStore runs, AnswerCache answers) : IServingRun
{
    private string? _seen;

    public async Task<string> CurrentRunIdAsync(CancellationToken ct)
    {
        var current = (await publish.CurrentAsync(ct))?.RunId ?? await runs.LatestCompletedRunIdAsync(ct) ?? "none";
        if (_seen is not null && _seen != current) answers.Clear();
        _seen = current;
        return current;
    }
}

/// <summary>A cached answer: the kept sentences and the footer the done event carried.</summary>
public sealed record CachedAnswer(string Text, AnswerFooter Footer);

/// <summary>
/// Section 19.5: answers in process memory, bounded in size and expiring after 24 hours, keyed by question, access scope,
/// mode, index run, model digest and prompt version. Only answers that passed the gate with a clean probe verdict while
/// no index run was in flight are stored; losing them on restart is acceptable, and they never touch disk.
/// </summary>
public sealed class AnswerCache(IOptionsMonitor<LlmClientSettings> llm) : IDisposable
{
    public const int MaxEntries = 1000;
    private MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    /// <summary>Set per request from <see cref="IServingRun"/> before the lookup.</summary>
    public string IndexRunId { get; set; } = "none";

    private string Key(string question, AccessScope scope, string mode) =>
        AnswerCacheKey.For(question, scope, mode, IndexRunId, llm.Get("answering").Digest, AnswerCacheKey.PromptVersion(mode));

    public bool TryGet(string question, AccessScope scope, string mode, out CachedAnswer cached)
    {
        if (_cache.TryGetValue(Key(question, scope, mode), out CachedAnswer? hit) && hit is not null) { cached = hit; return true; }
        cached = null!;
        return false;
    }

    public void Store(string question, AccessScope scope, string mode, FinalAnswer final) =>
        _cache.Set(Key(question, scope, mode), new CachedAnswer(final.Text, final.Footer),
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24) });

    public int Count => _cache.Count;

    /// <summary>Chapter 20's publish step clears every entry instead of waiting out the 24-hour expiry.</summary>
    public void Clear()
    {
        var old = Interlocked.Exchange(ref _cache, new MemoryCache(new MemoryCacheOptions { SizeLimit = MaxEntries }));
        old.Dispose();
    }

    public void Dispose() => _cache.Dispose();
}
