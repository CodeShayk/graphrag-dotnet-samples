using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Tests.Search;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Tests.Security;

// Chapter 20: erasure reaches the summary and report replies above erased units, an update evicts a changed document's
// superseded units, and the hidden-block setting keys the chunk outputs and the resume check.
public sealed class ErasureScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (FileStageOutputStore Outputs, FileDistributedCache Cache) Stores()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "atlas-erase-" + Guid.NewGuid().ToString("N"))).FullName;
        return (new FileStageOutputStore(Path.Combine(root, "outputs")), new FileDistributedCache(Path.Combine(root, "cache")));
    }

    private static async Task CacheUnderAsync(FileDistributedCache cache, string scope, string key)
    {
        using (CacheScope.Begin(scope))
            await cache.SetAsync(key, [1, 2, 3], new DistributedCacheEntryOptions(), Ct);
    }

    private static ResolvedGraph Graph() => new(
        [
            new("service:carrier-portal", "CarrierPortal", "SERVICE", "d", ["CarrierPortal"], 1, ["eng-all"], false, ["u-0457", "u-rbcp"], ["DOC-WIKI-0457", "DOC-RB-carrier-portal"], 2),
            new("vendor:northwind-telematics", "Northwind Telematics", "VENDOR", "d", ["Northwind Telematics"], 1, ["eng-all"], false, ["u-0457"], ["DOC-WIKI-0457"], 1),
            new("service:billing-service", "BillingService", "SERVICE", "d", ["BillingService"], 0, ["eng-all"], false, ["u-other"], ["DOC-WIKI-0088"], 1),
        ],
        [new("vendor:northwind-telematics", "service:carrier-portal", "", "Handles onboarding.", 1, ["u-0457"], ["eng-all"], false)], 0);

    private static IReadOnlyList<GraphCommunity> Communities() =>
    [
        new("c0", 0, null, ["service:billing-service", "service:carrier-portal", "vendor:northwind-telematics"]),
        new("c0.0", 1, "c0", ["service:carrier-portal", "vendor:northwind-telematics"]),
        new("c0.1", 1, "c0", ["service:billing-service"]),
    ];

    [Fact]
    public void DerivedScopes_CoverTheUnit_TheSummariesItSupported_AndTheCommunitiesAbove()
    {
        var scopes = ErasureCascade.DerivedScopes(["u-0457"], Graph(), Communities());
        Assert.Contains("u-0457", scopes);
        Assert.Contains(CacheScope.Summary("service:carrier-portal"), scopes);
        Assert.Contains(CacheScope.Summary("vendor:northwind-telematics"), scopes);
        Assert.Contains(CacheScope.Summary("vendor:northwind-telematics|service:carrier-portal|"), scopes);
        Assert.Contains("c0", scopes);
        Assert.Contains("c0.0", scopes);
        Assert.DoesNotContain("c0.1", scopes);                                            // no erased support below it
        Assert.DoesNotContain(CacheScope.Summary("service:billing-service"), scopes);
        Assert.Equal(["u-0457"], ErasureCascade.DerivedScopes(["u-0457"], null, null));  // outside an update: unit scopes only
    }

    [Fact]
    public async Task Erasure_EvictsSummaryAndReportReplies_AndCountsWhatIsLeft()
    {
        var (outputs, cache) = Stores();
        await outputs.PutAsync("chunk", "DOC-WIKI-0457-k1", new List<TextUnit> { SearchWorld.U("u-0457", "DOC-WIKI-0457", "Legacy page.") }, Ct);
        await CacheUnderAsync(cache, "u-0457", "extraction-reply");
        await CacheUnderAsync(cache, CacheScope.Summary("service:carrier-portal"), "carrier-summary");
        await CacheUnderAsync(cache, CacheScope.Summary("vendor:northwind-telematics|service:carrier-portal|"), "relationship-summary");
        await CacheUnderAsync(cache, "c0.0", "report-reply");
        await CacheUnderAsync(cache, CacheScope.Summary("service:billing-service"), "billing-summary");   // unrelated

        await new ErasureCascade(outputs, cache, new IndexRunContextAccessor()).EvictAsync(["DOC-WIKI-0457"], Graph(), Communities(), Ct);

        foreach (var key in new[] { "extraction-reply", "carrier-summary", "relationship-summary", "report-reply" })
            Assert.Null(await cache.GetAsync(key, Ct));
        Assert.NotNull(await cache.GetAsync("billing-summary", Ct));
        var record = (await outputs.GetAsync<ErasureRecord>("erasure", "DOC-WIKI-0457", Ct))!;
        Assert.Equal((4, 0), (record.CacheEntries, record.ResidualCacheEntries));
    }

    [Fact]
    public async Task Update_EvictsAChangedDocumentsSupersededUnits_AndKeepsTheUnitsItStillHas()
    {
        var (outputs, cache) = Stores();
        var same = SearchWorld.U("u-same", "DOC-WIKI-0457", "Onboarding steps.");
        var old = SearchWorld.U("u-old", "DOC-WIKI-0457", "Old text with the hidden block.");
        var fresh = SearchWorld.U("u-new", "DOC-WIKI-0457", "New text.");
        await outputs.PutAsync("chunk", "DOC-WIKI-0457-old", new List<TextUnit> { same, old }, Ct);
        await outputs.PutAsync("chunk", "DOC-WIKI-0457-new", new List<TextUnit> { same, fresh }, Ct);
        await outputs.PutAsync("extract", "u-old-k", new { x = 1 }, Ct);
        await outputs.PutAsync("extract", "u-same-k", new { x = 2 }, Ct);
        await CacheUnderAsync(cache, "u-old", "old-reply");
        await CacheUnderAsync(cache, "u-same", "same-reply");

        var records = await new ErasureCascade(outputs, cache, new IndexRunContextAccessor())
            .EvictSupersededAsync(new Dictionary<string, string> { ["DOC-WIKI-0457"] = "DOC-WIKI-0457-new" }, Ct);

        var record = Assert.Single(records);
        Assert.Equal(["u-old"], record.TextUnitIds);
        Assert.Null(await cache.GetAsync("old-reply", Ct));
        Assert.NotNull(await cache.GetAsync("same-reply", Ct));                          // the unit survives unchanged: keep its reply
        Assert.False(await outputs.HasAsync("extract", "u-old-k", Ct));
        Assert.True(await outputs.HasAsync("extract", "u-same-k", Ct));
        Assert.False(await outputs.HasAsync("chunk", "DOC-WIKI-0457-old", Ct));
        Assert.True(await outputs.HasAsync("chunk", "DOC-WIKI-0457-new", Ct));
        Assert.Equal(0, record.ResidualCacheEntries);
    }

    [Fact]
    public void StripHiddenBlocks_KeysTheChunkOutputs_AndARecordedRunWithTheOtherValueCantBeResumed()
    {
        var versions = new RunVersions("atlas-qwen3-8k", "aaa", "nomic-embed-text", "e", "0.40.15", "norm-v2", "chunker@v1",
            new Dictionary<string, string>(), new Dictionary<string, string>(), "5.26", null);
        Dictionary<string, string> Settings(string strip) => new() { ["Atlas:Chunking:Size"] = "600", ["Atlas:Chunking:StripHiddenBlocks"] = strip };
        var doc = new Core.Parsing.Document("DOC-WIKI-0457", "wiki/WIKI-0457.html", Core.Parsing.SourceFormat.Html, "t", null, "eng-all", "h", [],
            new Dictionary<string, string>());
        Assert.NotEqual(StageKeys.Chunk(doc, new RunKeyInputs(versions, Settings("true"))), StageKeys.Chunk(doc, new RunKeyInputs(versions, Settings("false"))));
        Assert.Equal("Settings[Atlas:Chunking:StripHiddenBlocks]",
            RunComparison.FirstDifference(versions, Settings("true"), new RunConfiguration(versions, Settings("false"))));
        Assert.Null(RunComparison.FirstDifference(versions, Settings("true"), new RunConfiguration(versions, Settings("true"))));
    }
}
