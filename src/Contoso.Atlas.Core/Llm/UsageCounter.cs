using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Llm;

/// <summary>
/// Running totals of the token counts providers report in <see cref="ChatResponse.Usage"/>, for calls that reached
/// the model (Chapter 13's run record keeps them per stage). The counting client sits inside the response cache, so
/// a cache hit adds nothing.
/// </summary>
public sealed class UsageCounter
{
    private long _input, _output, _calls;

    public (long Calls, long InputTokens, long OutputTokens) Totals =>
        (Interlocked.Read(ref _calls), Interlocked.Read(ref _input), Interlocked.Read(ref _output));

    public void Add(UsageDetails? usage)
    {
        Interlocked.Increment(ref _calls);
        Interlocked.Add(ref _input, usage?.InputTokenCount ?? 0);
        Interlocked.Add(ref _output, usage?.OutputTokenCount ?? 0);
    }
}

/// <summary>Adds each response's usage to a <see cref="UsageCounter"/>.</summary>
public sealed class UsageCountingChatClient(IChatClient inner, UsageCounter counter) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        counter.Add(response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            foreach (var content in update.Contents.OfType<UsageContent>())
                usage = content.Details;
            yield return update;
        }
        counter.Add(usage);
    }
}

/// <summary>
/// Chapter 18: response-cache lookups and misses per keyed client. One counting client sits outside the cache (every
/// lookup) and one inside it (every miss that reached the model); hits are the difference.
/// </summary>
public sealed class CacheCounters
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long[]> _counts = new(StringComparer.Ordinal);

    public (long Hits, long Misses) For(string key)
    {
        var c = _counts.GetOrAdd(key, _ => new long[2]);
        long lookups = Interlocked.Read(ref c[0]), misses = Interlocked.Read(ref c[1]);
        return (lookups - misses, misses);
    }

    internal void Count(string key, bool miss) => Interlocked.Increment(ref _counts.GetOrAdd(key, _ => new long[2])[miss ? 1 : 0]);
}

/// <summary>Counts calls into <see cref="CacheCounters"/>: outside the cache as lookups, inside it as misses.</summary>
public sealed class CacheCountingChatClient(IChatClient inner, CacheCounters counters, string key, bool inside) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        counters.Count(key, inside);
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        counters.Count(key, inside);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }
}
