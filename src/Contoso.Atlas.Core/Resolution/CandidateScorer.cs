using System.Numerics.Tensors;

namespace Contoso.Atlas.Core.Resolution;

// Names: the normalized name of every mention merged into the entity, canonical name included.
public sealed record EntityVector(string Id, string Type, IReadOnlySet<string> Names,
                                  ReadOnlyMemory<float> Vector);
public sealed record CandidatePair(EntityVector A, EntityVector B, double Cosine,
                                   bool Support, bool InitialsOnly, bool QualifierConflict);
public enum CandidateDecision { KeepApart, Adjudicate, Merge }   // the default is the safe value
public sealed record ResolutionThresholds(double High, double Low);

public static class CandidateScorer
{
    private static readonly HashSet<string> Qualifiers =
        ["staging", "stage", "dev", "test", "qa", "canary", "legacy", "sandbox"];
    private static readonly HashSet<string> Generic =       // nearly every name carries one
        ["service", "svc", "team", "platform", "api", "worker"];

    public static CandidatePair Score(EntityVector a, EntityVector b)
    {
        var pairs = (from x in a.Names from y in b.Names
                     select (X: x.Split('-'), Y: y.Split('-'))).ToList();
        var shared = pairs.Any(p => Lexical([.. p.X.Except(Generic)], [.. p.Y.Except(Generic)]));
        var initials = pairs.Any(p => IsInitials(p.X, p.Y) || IsInitials(p.Y, p.X));   // full tokens: ROS needs "service"
        var qualifier = !QualifiersOf(a).SetEquals(QualifiersOf(b));
        var cosine = TensorPrimitives.CosineSimilarity(a.Vector.Span, b.Vector.Span);
        return new CandidatePair(a, b, cosine, shared || initials, initials && !shared, qualifier);
    }

    public static CandidateDecision Decide(CandidatePair p, ResolutionThresholds t) => p switch
    {
        { QualifierConflict: true }                         => CandidateDecision.KeepApart,
        { Cosine: var c } when c < t.Low                    => CandidateDecision.KeepApart,
        { InitialsOnly: true }                              => CandidateDecision.Adjudicate,
        { Cosine: var c, Support: true } when c >= t.High   => CandidateDecision.Merge,
        _                                                   => CandidateDecision.Adjudicate
    };

    /// <summary>Blocking's lexical test: the two names share a non-generic token, or one token prefixes another.</summary>
    public static bool SharesToken(string a, string b) =>
        Lexical([.. a.Split('-').Except(Generic)], [.. b.Split('-').Except(Generic)]);

    private static bool Lexical(string[] x, string[] y) =>
        x.Intersect(y).Any() || x.Any(s => y.Any(t => Prefix(s, t) || Prefix(t, s)));
    private static HashSet<string> QualifiersOf(EntityVector e) =>
        e.Names.SelectMany(n => n.Split('-')).Where(Qualifiers.Contains).ToHashSet();
    private static bool IsInitials(string[] full, string[] abbrev) =>
        full.Length > 1 && abbrev.Length == 1 && string.Concat(full.Select(t => t[0])) == abbrev[0];
    private static bool Prefix(string a, string b) => b.Length >= 3 && a.StartsWith(b, StringComparison.Ordinal);
}
