namespace Contoso.Atlas.Core.Resolution;

public enum MergeLogKind { KeepApart, Merge, Undo }   // an unset kind blocks, never merges

public sealed record Mention(string MentionId, string TextUnitId, string DocumentId, string Name,
    string Type, string Description, bool Flagged, string OriginalId, string CanonicalId);

public sealed record MergeLogEntry(
    string MergeId, MergeLogKind Kind, DateTimeOffset At, int Tier, string SurvivorId,
    string AbsorbedId, double? Score, string? Verdict, string Reason,
    IReadOnlyList<string> EvidenceDocumentIds, IReadOnlyList<string> MovedMentionIds);

public sealed class MergeLog
{
    private readonly TimeProvider _clock;
    private readonly List<MergeLogEntry> _entries;
    private readonly HashSet<(string, string)> _keepApart = [];

    public MergeLog(TimeProvider clock, IEnumerable<MergeLogEntry> loaded)
    {
        _clock = clock;
        _entries = [.. loaded];
        foreach (var e in _entries.Where(e => e.Kind != MergeLogKind.Merge))
            _keepApart.Add(Key(e.SurvivorId, e.AbsorbedId));
    }

    public IReadOnlyList<MergeLogEntry> Entries => _entries;

    public TimeProvider Clock => _clock;

    /// <summary>Appends a merge. A merge of a kept-apart pair is refused: the caller checks groups first.</summary>
    public void Record(MergeLogEntry entry)
    {
        if (entry.Kind != MergeLogKind.Merge)
            throw new ArgumentException("Record appends merges; use KeepApart or Undo for the other kinds.", nameof(entry));
        if (IsKeptApart(entry.SurvivorId, entry.AbsorbedId))
            throw new InvalidOperationException($"{entry.SurvivorId} and {entry.AbsorbedId} are kept apart.");
        _entries.Add(entry);
    }

    public bool IsKeptApart(string a, string b) => _keepApart.Contains(Key(a, b));
    public bool IsKeptApart(IReadOnlyCollection<string> groupA, IReadOnlyCollection<string> groupB) =>
        groupA.Any(a => groupB.Any(b => IsKeptApart(a, b)));

    // Alias scopes: (a, b, 2, null, reason). Adjudication: (a, b, 4, "different", reason).
    public void KeepApart(string a, string b, int tier, string? verdict, string reason)
    {
        _keepApart.Add(Key(a, b));
        _entries.Add(new MergeLogEntry($"keep:{a}|{b}", MergeLogKind.KeepApart, _clock.GetUtcNow(),
            tier, a, b, null, verdict, reason, [], []));
    }

    public void Undo(string mergeId, IDictionary<string, Mention> mentions, string reason)
    {
        var merge = _entries.Single(e => e.MergeId == mergeId && e.Kind == MergeLogKind.Merge);
        foreach (var id in merge.MovedMentionIds)
            mentions[id] = mentions[id] with { CanonicalId = merge.AbsorbedId };
        _keepApart.Add(Key(merge.SurvivorId, merge.AbsorbedId));
        _entries.Add(merge with { MergeId = $"{mergeId}:undo", Kind = MergeLogKind.Undo,
                                  At = _clock.GetUtcNow(), Reason = reason });
    }

    private static (string, string) Key(string a, string b) =>
        string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
}
