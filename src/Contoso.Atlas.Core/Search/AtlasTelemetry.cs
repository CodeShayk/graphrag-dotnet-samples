using System.Diagnostics;

namespace Contoso.Atlas.Core.Search;

/// <summary>
/// Listing 19.7: the trace source for retrieval steps (local.seeds, local.expand, local.budget, global.plan,
/// global.map), beside Chapter 4's "Atlas.Llm" model spans. Nothing is recorded until a tracer
/// provider subscribes to "Atlas.Search" (ServiceDefaults does).
/// </summary>
public static class AtlasTelemetry
{
    public static readonly ActivitySource Search = new("Atlas.Search");

    /// <summary>The indexer's source, for stage spans and the GPU schedule's pause and resume events.</summary>
    public static readonly ActivitySource Indexing = new("Atlas.Indexing");
}
