namespace Contoso.Atlas.Core.Search.Local;

public sealed class LocalSearchOptions                     // bound from Atlas:Search:Local
{
    public int MaxTokens { get; set; } = 12000;
    public double TextUnitProp { get; set; } = 0.5;
    public double CommunityProp { get; set; } = 0.15;
    public int TopKEntities { get; set; } = 10;
    public int SimilarityPool { get; set; } = 100;
    public int Hops { get; set; } = 2;
    public int NextHopFrontier { get; set; } = 10;
    public int FetchPerEntity { get; set; } = 40;
    public int MaxRelationshipsPerEntity { get; set; } = 10;
    public int AnswerReserveTokens { get; set; } = 1000;
}

public sealed record LocalBudget(int Total, int TextUnits, int Reports, int EntitiesAndRelationships)
{
    public static LocalBudget For(LocalSearchOptions o, int loadedContext, double ratio, int fixedPromptTokens)
    {
        if (o.TextUnitProp + o.CommunityProp > 1)
            throw new InvalidOperationException("TextUnitProp + CommunityProp must not exceed 1.");
        int fits = (int)Math.Floor((loadedContext - o.AnswerReserveTokens) / ratio) - fixedPromptTokens;
        int total = Math.Min(o.MaxTokens, fits);
        int units = (int)(total * o.TextUnitProp);
        int reports = (int)(total * o.CommunityProp);
        return new(total, units, reports, total - units - reports);
    }

    /// <summary>The same budget scaled for the one rebuild after a suspect probe verdict (three-quarters, Chapter 12).</summary>
    public LocalBudget Scaled(double factor)
    {
        int total = (int)(Total * factor);
        int units = (int)(TextUnits * factor);
        int reports = (int)(Reports * factor);
        return new(total, units, reports, total - units - reports);
    }
}
