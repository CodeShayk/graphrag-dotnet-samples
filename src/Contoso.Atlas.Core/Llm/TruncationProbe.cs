using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Core.Llm;

public sealed class TruncationProbeOptions
{
    public double? MinRatio { get; set; }              // null until calibrated
    public int CeilingSlackTokens { get; set; } = 64;
}

public sealed record ProbeVerdict(bool Suspect, string Reason);

public sealed class TruncationProbe(IOptions<TruncationProbeOptions> options)
{
    public ProbeVerdict Check(int estimatedTokens, long? reportedTokens, int loadedContext)
    {
        var o = options.Value;
        if (reportedTokens is not long reported)
            return new(true, "provider reported no prompt token count");
        if (reported >= loadedContext - o.CeilingSlackTokens)
            return new(true, $"reported {reported} is at the loaded context {loadedContext}");
        if (o.MinRatio is double min && reported < estimatedTokens * min)
            return new(true, $"reported {reported} is under {min:P0} of estimate {estimatedTokens}");
        return new(false, "ok");
    }

    public static double Calibrate(IEnumerable<(int Estimated, long Reported)> fittingSamples, double slack = 0.05) =>
        fittingSamples.Min(s => (double)s.Reported / s.Estimated) - slack;
}
