namespace Contoso.Atlas.Core.Resolution;

public sealed record DatedRelationship(
    string SourceId, string TargetId, string Kind,          // OWNS, LEADS or MEMBER_OF
    DateOnly? ValidFrom, DateOnly? ValidTo, bool ValidToInferred,
    DateOnly? ObservedFrom, DateOnly? ObservedTo, double Weight, IReadOnlySet<string> Provenance);

public static class Timelines
{
    public static (string Key, string Holder) TimelineOf(DatedRelationship e) =>
        e.Kind == "MEMBER_OF" ? ($"{e.Kind}:{e.SourceId}", e.TargetId)
                              : ($"{e.Kind}:{e.TargetId}", e.SourceId);

    public static IEnumerable<DatedRelationship> CloseIntervals(IEnumerable<DatedRelationship> edges) =>
        edges.GroupBy(e => TimelineOf(e).Key).SelectMany(timeline =>
        {
            var ordered = timeline.OrderBy(e => e.ValidFrom ?? e.ObservedFrom).ToList();
            return ordered.Select((e, i) =>
            {
                var next = ordered.Skip(i + 1)            // first stated start of a different holder
                    .Where(n => TimelineOf(n).Holder != TimelineOf(e).Holder && n.ValidFrom is not null)
                    .Select(n => n.ValidFrom).FirstOrDefault();
                return e.ValidTo is null && next is not null && (e.ObservedTo is null || e.ObservedTo < next)
                    ? e with { ValidTo = next, ValidToInferred = true }
                    : e;
            });
        });

    public static IEnumerable<DatedRelationship> AsOf(
        IEnumerable<DatedRelationship> edges, string timelineKey, DateOnly date) =>
        edges.Where(e => TimelineOf(e).Key == timelineKey
                      && (e.ValidFrom ?? e.ObservedFrom) <= date
                      && (e.ValidTo is null || date < e.ValidTo));
}
