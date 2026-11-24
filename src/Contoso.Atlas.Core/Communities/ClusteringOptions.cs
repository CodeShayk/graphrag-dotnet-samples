namespace Contoso.Atlas.Core.Communities;

/// <summary>
/// Atlas:Clustering. Resolution, Seed, MaxClusterSize and Theta bind by name; the three hub keys have no counterpart
/// on <see cref="LeidenSettings"/> and are mapped onto its <see cref="HubPolicy"/> by <see cref="ToSettings"/>.
/// </summary>
public sealed class ClusteringOptions
{
    public const string SectionName = "Atlas:Clustering";

    public double Resolution { get; set; } = 1.0;
    public int Seed { get; set; } = 42;
    public int MaxClusterSize { get; set; } = 10;
    public double Theta { get; set; } = 0.01;

    /// <summary>Hubs removed from clustering (context, not content, such as the company's own name). Curated; empty by default.</summary>
    public List<string> ExcludedEntityIds { get; set; } = [];

    /// <summary>Hubs whose edge weights are multiplied by <see cref="DownWeightFactor"/>. Curated; empty by default.</summary>
    public List<string> DownWeightedEntityIds { get; set; } = [];

    public double DownWeightFactor { get; set; } = 0.25;

    public LeidenSettings ToSettings(int? seed = null) => new(
        Resolution, Theta, seed ?? Seed, MaxClusterSize,
        new HubPolicy(
            Excluded: [.. ExcludedEntityIds.Distinct().Order(StringComparer.Ordinal)],
            DownWeighted: [.. DownWeightedEntityIds.Distinct().Order(StringComparer.Ordinal)],
            Factor: DownWeightFactor));
}
