using System.Collections.Concurrent;
using Contoso.Atlas.Core.Search.Local;

namespace Contoso.Atlas.Core.Search.Drift;

/// <summary>Atlas:Search:Drift (Table 16.1).</summary>
public sealed class DriftSearchOptions
{
    public int PrimerReports { get; set; } = 10;
    public int PrimerFolds { get; set; } = 2;
    public int Depth { get; set; } = 1;
    public int FollowUpsPerRound { get; set; } = 4;
    public int MaxDegreeOfParallelism { get; set; } = 2;   // = OLLAMA_NUM_PARALLEL
    public double RepeatSimilarity { get; set; } = 0.95;

    /// <summary>Soft: checked between rounds, starting after the primer.</summary>
    public TimeSpan Deadline { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The local step's proportions: the primer already read the reports.</summary>
    public double TextUnitProp { get; set; } = 0.7;
    public double CommunityProp { get; set; } = 0.05;

    public int PrimerReserveTokens { get; set; } = 1000;
    public int ReduceReserveTokens { get; set; } = 1000;

    /// <summary>The known-so-far summary passed to each follow-up: the best primer answer, cut to this many words.</summary>
    public int KnownSoFarWords { get; set; } = 150;
}

/// <summary>A scored answer from a primer fold or a follow-up's local search, with citations resolved to documents.</summary>
public sealed record IntermediateAnswer(string Id, string Kind, int Depth, string Question, string Text, int Score,
    IReadOnlyList<string> FollowUps, IReadOnlyList<Citation> Citations);

/// <summary>One model or embedding call as the trace records it.</summary>
public sealed record DriftCall(string Kind, int Depth, long? InputTokens, long? OutputTokens, double Seconds, string Outcome);

/// <summary>
/// The trace of one DRIFT question: every call with its kind, depth, tokens and duration, the follow-ups asked, not
/// asked and dropped as repeats, folds and reports left unread, and whether the deadline cut the rounds short.
/// </summary>
public sealed class DriftTrace
{
    private readonly ConcurrentQueue<DriftCall> _calls = new();
    private readonly ConcurrentQueue<(FollowUp FollowUp, string Outcome)> _followUps = new();
    private int _unread;

    public IReadOnlyList<DriftCall> Calls => [.. _calls];
    public IReadOnlyList<(FollowUp FollowUp, string Outcome)> FollowUps => [.. _followUps];
    public int? DeadlineReachedAtDepth { get; private set; }
    public int UnreadReports => _unread;

    public void Call(DriftCall call) => _calls.Enqueue(call);
    public void Asked(FollowUp f) => _followUps.Enqueue((f, "asked"));
    public void NotAsked(FollowUp f) => _followUps.Enqueue((f, "not asked: round full"));
    public void Repeat(FollowUp f) => _followUps.Enqueue((f, "repeat"));
    public void DeadlineReached(int depth) => DeadlineReachedAtDepth = depth;
    public void Unread(int reports) => Interlocked.Add(ref _unread, reports);

    public IReadOnlyDictionary<string, int> CallsByKind() =>
        Calls.GroupBy(c => c.Kind).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    /// <summary>Table 16.2's nominal answering calls and the ceiling 8d + 7 for a depth-d question.</summary>
    public static (int Nominal, int Ceiling, int Waves) Envelope(int depth, int folds = 2, int perRound = 4, int slots = 2) =>
        (folds + depth * perRound + 1, 8 * depth + 7, (int)Math.Ceiling(folds / (double)slots) + depth * (int)Math.Ceiling(perRound / (double)slots) + 1);
}
