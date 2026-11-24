using Microsoft.Extensions.AI;

namespace Contoso.Atlas.Core.Llm;

/// <summary>
/// Chapter 18: a per-question seed and temperature for the answering client, from the ask request. While a scope is
/// open (it flows through awaits and Parallel.ForEachAsync), every answering call takes these values instead of
/// Atlas:Llm:answering's, and global search's plan takes the seed as its ShuffleSeed. The values are set before the
/// response cache, so a new seed misses it (Chapter 4's key covers the options).
/// </summary>
public sealed record AnswerSampling(long? Seed, float? Temperature)
{
    private static readonly AsyncLocal<AnswerSampling?> Ambient = new();

    public static AnswerSampling? Current => Ambient.Value;

    public static IDisposable Use(long? seed, float? temperature)
    {
        var previous = Ambient.Value;
        Ambient.Value = seed is null && temperature is null ? previous : new AnswerSampling(seed, temperature);
        return new Restore(previous);
    }

    /// <summary>Applied to the answering client's options before Chapter 4's defaults fill what is still unset.</summary>
    public static void ApplyTo(ChatOptions options)
    {
        if (Current is not { } s) return;
        if (s.Seed is { } seed) options.Seed = seed;
        if (s.Temperature is { } t) options.Temperature = t;
    }

    private sealed class Restore(AnswerSampling? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
