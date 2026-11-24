using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Contoso.Atlas.Core.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Llm;

// One SemaphoreSlim per derived model, sized to OLLAMA_NUM_PARALLEL.
public sealed class SlotGateChatClient(IChatClient inner, SemaphoreSlim slots)
    : DelegatingChatClient(inner)
{
    // GetResponseAsync: the same wait, RecordWait, try and release around the base call.
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();
        await slots.WaitAsync(cancellationToken);
        RecordWait(start);
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        finally { slots.Release(); }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();
        await slots.WaitAsync(cancellationToken);
        RecordWait(start);
        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(
                               messages, options, cancellationToken))
                yield return update;
        }
        finally { slots.Release(); }
    }

    // The gate sits outside telemetry, so the wait lands on the calling step's span.
    private static void RecordWait(long start) =>
        Activity.Current?.AddEvent(new ActivityEvent("atlas.slot.wait",
            tags: new ActivityTagsCollection
            {
                ["wait_ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds
            }));
}

/// <summary>
/// The semaphores behind <see cref="SlotGateChatClient"/>, keyed by model name, so every client that calls
/// atlas-qwen3-16k shares one gate and the judge's model gets its own. Sized by Atlas:Serving:SlotsPerModel (2).
/// </summary>
public sealed class SlotGates(IOptions<ServingOptions> options)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public SemaphoreSlim For(string model) =>
        _gates.GetOrAdd(model, _ => new SemaphoreSlim(options.Value.SlotsPerModel, options.Value.SlotsPerModel));
}
