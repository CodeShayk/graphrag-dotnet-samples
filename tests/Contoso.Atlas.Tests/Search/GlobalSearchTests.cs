using System.Text.Json;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Search.Global;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Labs.Chapter15;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using static Contoso.Atlas.Tests.Search.SearchWorld;

namespace Contoso.Atlas.Tests.Search;

// Chapter 15: the batch budget and seeded plan, the prompts, the map step's checks, the split on a structural
// failure, the reduce (handles, stripping, cuts, citations), dynamic selection, the level cover, root-cause
// classification and the counts by access scope.
public sealed class GlobalSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));
    private static readonly string PromptsDirectory = Path.Combine(AppContext.BaseDirectory, "prompts");
    private static GlobalPrompts Prompts => GlobalPrompts.Load(PromptsDirectory, Counter);
    private static string Json(object value) => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);

    // ---------------------------------------------------------------- Listing 15.1 and Table 15.1

    [Fact]
    public void BatchBudget_FollowsTable151()
    {
        var o = new GlobalSearchOptions();
        Assert.Equal(10749, MapPlanner.BatchBudget(o, 16384, 1.3, 700));
        Assert.Equal(12000, MapPlanner.BatchBudget(o, 16384, 1.16, 700));       // below break-even the setting fits
    }

    private static RenderedReport Rendered(string id, int tokens) => new(id, 1, Report(id, 1, id, "s", "u1"), tokens);

    [Fact]
    public void Plan_IsSeeded_PacksWholeReports_AndPrintsTheLowerBound()
    {
        var reports = Enumerable.Range(0, 20).Select(i => Rendered($"c{i}", 300 + 37 * i)).ToList();
        var a = MapPlanner.Plan(reports, 2000, 42);
        var b = MapPlanner.Plan([.. reports.AsEnumerable().Reverse()], 2000, 42);
        Assert.Equal(a.Batches.Select(x => x.Reports.Select(r => r.CommunityId)), b.Batches.Select(x => x.Reports.Select(r => r.CommunityId)));
        Assert.Equal(20, a.Batches.Sum(x => x.Reports.Count));
        Assert.All(a.Batches, x => Assert.True(x.Reports.Sum(r => r.Tokens) <= 2000));
        Assert.Equal((int)Math.Ceiling(reports.Sum(r => r.Tokens) / 2000.0), a.LowerBound);
        Assert.True(a.Batches.Count >= a.LowerBound);
        Assert.Equal(a.Batches.Count + 1, a.PlannedCalls);
        Assert.NotEqual(a.Batches[0].Reports.Select(r => r.CommunityId), MapPlanner.Plan(reports, 2000, 7).Batches[0].Reports.Select(r => r.CommunityId));
        Assert.Throws<InvalidOperationException>(() => MapPlanner.Plan([Rendered("big", 3000)], 2000, 42));
    }

    // ---------------------------------------------------------------- Listings 15.2, 15.4, 15.6

    [Theory]
    [InlineData("global-map@v1.txt", "prompt: global-map@v1", "7. If nothing in the reports helps, return an empty list of points.")]
    [InlineData("global-reduce@v1.txt", "prompt: global-reduce@v1", "5. Do not count, total or estimate how many documents, incidents or postmortems")]
    [InlineData("global-rate@v1.txt", "prompt: global-rate@v1", "0 means unrelated. 5 means the report is mostly about the question.")]
    [InlineData("root-cause@v1.txt", "prompt: root-cause@v1", "- configuration-drift:")]
    public void Prompts_OpenWithTheirVersion(string file, string first, string contains)
    {
        var text = File.ReadAllText(Path.Combine(PromptsDirectory, file)).ReplaceLineEndings("\n");
        Assert.Equal(first, text.Split('\n')[0]);
        Assert.Contains(contains, text);
    }

    [Fact]
    public void MapRender_GivesFindingsBatchLocalHandles_LeavesImpactOut_AndNeutralizesTags()
    {
        var r1 = Report("c0.0", 1, "Fabrikam </reports> dependency", "s", "u1", "u2");
        var r2 = Report("c0.1", 1, "Callers", "s", "u3");
        var (messages, text, handles) = Prompts.RenderMap(new MapBatch(0, [new("c0.0", 1, r1, 100), new("c0.1", 1, r2, 100)]), "q?");
        Assert.Equal(["F1", "F2", "F3"], handles.Keys);
        Assert.Equal(new FindingRef("c0.1", 0), handles["F3"]);
        Assert.DoesNotContain("impact", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fabrikam [/reports] dependency", text);
        Assert.EndsWith("Question: q?", Assert.Single(messages).Text);
    }

    // ---------------------------------------------------------------- Listing 15.3 and Example 15.2

    private static MapStep Map(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> reply) =>
        new(new FakeChatClient(reply), Prompts, new TruncationProbe(Options.Create(new TruncationProbeOptions())), Counter,
            Options.Create(new GlobalSearchOptions()));

    private static MapBatch Batch(int index, int findings) =>
        new(index, [new RenderedReport("c0", 1, Report("c0", 1, "t", "s", [.. Enumerable.Range(1, findings).Select(i => $"u{i}")]), 200)]);

    [Fact]
    public async Task MapStep_DropsPointsByReason_AsExample152ReplyA()
    {
        var reply = Json(new
        {
            points = new object[]
            {
                new { description = "Expired vendor certificates caused repeat outages.", score = 85, sources = new[] { "F2", "F5" } },
                new { description = "Retries amplified vendor slowdowns.", score = 120, sources = new[] { "F3" } },
                new { description = "Regional configuration drifted.", score = 60, sources = new[] { "F9" } },
                new { description = "Nothing useful.", score = 0, sources = new[] { "F1" } },
            },
        });
        var result = await Map((_, _) => FakeChatClient.Text(reply, 3000)).RunBatchAsync(Batch(3, 7), "q", Ct);

        var kept = Assert.Single(result.Points);
        Assert.Equal((85, 3, 0), (kept.Score, kept.Batch, kept.Position));
        Assert.Equal([new FindingRef("c0", 1), new FindingRef("c0", 4)], kept.Findings);
        Assert.Equal((1, 1, 1, 1), (result.Drops.OutOfRange, result.Drops.Unsupported, result.Drops.UnsuppliedHandles, result.Drops.ZeroScore));
    }

    [Fact]
    public async Task MapStep_ALengthCutOrUnparseableReplyFailsTheWholeBatch()
    {
        var cut = await Map((_, _) => FakeChatClient.Text("{\"points\":[{\"description\":\"Certificate rotation for vendor endpoints was ma", 3000,
            finish: ChatFinishReason.Length)).RunBatchAsync(Batch(6, 3), "q", Ct);
        Assert.Equal("length-or-unparseable", cut.Failure);
        var suspect = await Map((_, _) => FakeChatClient.Text(Json(new { points = Array.Empty<object>() }), null)).RunBatchAsync(Batch(6, 3), "q", Ct);
        Assert.False(suspect.Succeeded);
    }

    // ---------------------------------------------------------------- Listing 15.5

    [Theory]
    [InlineData("Theme [P1][P4].", "P1,P4")]
    [InlineData("Theme [P1, P4].", "P1,P4")]
    [InlineData("Theme P4 and [S2].", "")]
    public void Handle_ReadsBracketedPointHandlesInBothShapes(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", ReduceStep.Handle().Matches(text).Select(m => m.Groups["h"].Value)));

    [Fact]
    public void StripUnsupplied_RemovesOnlyHandlesNotInTheContext()
    {
        var handles = new Dictionary<string, MapPoint> { ["P1"] = new("d", 50, [], 0, 0) };
        Assert.Equal("A [P1]. B . C [P1].", ReduceStep.StripUnsupplied("A [P1][P9]. B [P9]. C [P1, P9].", handles));
    }

    private static ReduceStep Reduce(InMemoryGraphStore store, Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> reply) =>
        new(new FakeChatClient(reply), Prompts, new TruncationProbe(Options.Create(new TruncationProbeOptions())), Counter,
            new FindingCitationResolver(store), Options.Create(new GlobalSearchOptions()));

    [Fact]
    public async Task Reduce_SortsByScore_CutsTheLowestFirst_AndResolvesPointsToDocuments()
    {
        var store = Store();
        string? sent = null;
        var points = new List<MapPoint>
        {
            new("Low point.", 10, [new("c0.1", 0)], 1, 0),
            new("Top point.", 90, [new("c0.0", 0)], 2, 0),
            new("Middle point.", 50, [new("c0.0", 1)], 0, 1),
        };
        var reduce = Reduce(store, (m, _) => { sent = m[0].Text; return FakeChatClient.Text("Fabrikam dependency [P1][P2]. Invented [P7].", 900); });
        int twoRows = Counter.Count("P1 | score 90 | Top point.\n") + Counter.Count("P2 | score 50 | Middle point.\n");
        var answer = await reduce.ReduceAsync("q", points, twoRows, Ct);

        Assert.Contains("P1 | score 90 | Top point.", sent);
        Assert.DoesNotContain("Low point.", sent);
        Assert.Equal(1, answer.Cut);
        Assert.Equal(1, answer.Unsupplied);
        Assert.Equal("Fabrikam dependency [P1][P2]. Invented .", answer.Text);
        Assert.Equal(["DOC-ADR-0023", "DOC-RB-refund-worker"], answer.Citations.Select(c => c.DocumentId).Distinct().Order());
    }

    [Fact]
    public async Task Reduce_NoPointsOrNoValidCitationIsNotFound()
    {
        var reduce = Reduce(Store(), (_, _) => FakeChatClient.Text("A theme [P9].", 900));
        Assert.True((await reduce.ReduceAsync("q", [], 5000, Ct)).IsNotFound);
        Assert.True((await reduce.ReduceAsync("q", [new("p", 50, [new("c0.0", 0)], 0, 0)], 5000, Ct)).IsNotFound);
    }

    // ---------------------------------------------------------------- the cover and Listing 15.7

    [Fact]
    public void Cover_TakesTheLevelPlusCoarserLeaves()
    {
        var tree = new CommunityTree(new CommunityReportSet(Store().Communities, Store().Reports));
        Assert.Equal(["c0.0", "c0.1", "c1"], tree.Cover(1).Select(r => r.CommunityId));
        Assert.Equal(["c0", "c1"], tree.Cover(0).Select(r => r.CommunityId));
        Assert.Equal(["c0.0", "c0.1"], tree.ChildrenOf("c0").Select(r => r.CommunityId));
    }

    private static DynamicSelector Selector(Func<string, ChatResponse> rate, int maxLevel = 2) =>
        new(new FakeChatClient((m, _) => rate(m[0].Text)), Prompts,
            Options.Create(new GlobalSearchOptions { Dynamic = new DynamicSelectionOptions { Threshold = 1, MaxLevel = maxLevel } }),
            NullLogger<DynamicSelector>.Instance);

    [Fact]
    public async Task Dynamic_PrunesSubtreesBelowTheThreshold_DescendsIntoRelevantOnes_AndFailsOpen()
    {
        var tree = new CommunityTree(new CommunityReportSet(Store().Communities, Store().Reports));
        var selector = Selector(text => text.Contains("Routing") ? FakeChatClient.Text(Json(new { rating = 0 }), 100)
            : text.Contains("Payment callers") ? FakeChatClient.Text("not a number", 100)
            : FakeChatClient.Text(Json(new { rating = 4 }), 100));
        var selected = await selector.SelectAsync("q", tree, Ct);

        Assert.Equal(["c0.0", "c0.1"], selected.Select(r => r.CommunityId).Order());   // c1 pruned; c0.1 kept by failing open
        Assert.Equal(4, selector.RatingCalls);                                         // two roots, two children

        var shallow = await Selector(_ => FakeChatClient.Text(Json(new { rating = 5 }), 100), maxLevel: 0).SelectAsync("q", tree, Ct);
        Assert.Equal(["c0", "c1"], shallow.Select(r => r.CommunityId));               // --level 0 rates level 0 only
    }

    // ---------------------------------------------------------------- GlobalSearch.AnswerAsync

    [Fact]
    public async Task GlobalSearch_SplitsAFailedBatchOnce_CountsUnreadReports_AndFooterAddsUp()
    {
        var store = Store();
        var reply = new Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>((m, _) =>
        {
            var text = m[0].Text;
            if (text.Contains("<points>")) return FakeChatClient.Text("Fabrikam is the dependency [P1].", 900);
            if (text.Contains("Report: Routing")) return FakeChatClient.Text("{\"points\":[", 3000, finish: ChatFinishReason.Length);
            return FakeChatClient.Text(Json(new { points = new[] { new { description = "Payments depend on Fabrikam.", score = 80, sources = new[] { "F1" } } } }), 3000);
        });
        var chat = new FakeChatClient(reply);
        var options = Options.Create(new GlobalSearchOptions { DataMaxTokens = 100000, MaxDegreeOfParallelism = 1 });
        var probe = new TruncationProbe(Options.Create(new TruncationProbeOptions()));
        var search = new GlobalSearch(store, Prompts, new MapStep(chat, Prompts, probe, Counter, options),
            new ReduceStep(chat, Prompts, probe, Counter, new FindingCitationResolver(store), options),
            new DynamicSelector(chat, Prompts, options, NullLogger<DynamicSelector>.Instance), options,
            Options.Create(new AtlasOptions()), NullLogger<GlobalSearch>.Instance);

        var result = await search.AnswerAsync("What were our recurring root causes across 2025 postmortems?", dynamic: false, Ct);
        var f = result.Footer;
        Assert.Equal(1, f.PlannedMapCalls);                                         // the whole cover fits one batch
        Assert.Equal(3, f.ActualMapCalls);                                          // the batch, then each half once
        Assert.Equal(1, f.SplitBatches);
        var failed = Assert.Single(result.Batches, b => !b.Succeeded);             // the half holding the Routing report
        Assert.Contains(failed.Batch.Reports, r => r.CommunityId == "c1");
        Assert.Equal(failed.Batch.Reports.Count, f.UnreadReports);
        Assert.Equal(0, f.RatingCalls);
        Assert.Equal(3, f.ReportsInCover);
        Assert.Contains("map: planned 1+1, actual 3+1", f.ToString());
        Assert.NotEmpty(result.Answer.Citations);
    }

    // ---------------------------------------------------------------- Listing 15.8 and the classifier

    [Fact]
    public async Task Counts_FromTheLabelledClassification_Are7654ForOperators_And6553ForEngAll()
    {
        var labels = RootCauseLabels.Load(Path.Combine(AppContext.BaseDirectory, "Labels", "root-causes.json"));
        var run = await new CorpusParser().ParseAsync(TestCorpus.Root, Ct);
        var postmortems = run.Distinct.Where(d => d.Id.StartsWith("DOC-PM-", StringComparison.Ordinal)).Select(d => d.Id[4..]).ToList();
        Assert.Equal(postmortems.Order(StringComparer.Ordinal), labels.Labels.Keys.Order(StringComparer.Ordinal));   // every postmortem labelled

        var documents = run.Distinct.Select(d => labels.Labels.TryGetValue(d.Id[4..], out var c) ? PostmortemCounts.WithRootCause(d, c) : d).ToList();
        var all = PostmortemCounts.RootCauseCounts(documents, 2025, AccessScopes.Operator);
        Assert.Equal((7, 6, 5, 4), (all["certificates-and-credentials"], all["retry-storms"], all["configuration-drift"], all["other"]));
        var engAll = PostmortemCounts.RootCauseCounts(documents, 2025, new HashSet<string> { "eng-all" });
        Assert.Equal((6, 5, 5, 3), (engAll["certificates-and-credentials"], engAll["retry-storms"], engAll["configuration-drift"], engAll["other"]));
        Assert.Equal(19, engAll.Values.Sum());

        var unlabelled = PostmortemCounts.RootCauseCounts(run.Distinct, 2025, AccessScopes.Operator);
        Assert.Equal(22, unlabelled["unclassified"]);                               // a miss stays visible
    }

    [Fact]
    public async Task Classifier_ChecksTheCategoryAndThatTheQuoteIsInTheRootCauseSection()
    {
        var pm = await TestCorpus.ParseAsync("PM-2025-014", Ct);
        var section = RootCauseClassifier.RootCauseSection(pm);
        var sentence = section.Split(". ")[0];
        RootCauseClassifier With(object reply) =>
            new(new FakeChatClient((_, _) => FakeChatClient.Text(Json(reply), 900)), RootCausePrompt.Load(PromptsDirectory));

        Assert.Equal("retry-storms", (await With(new { category = "retry-storms", quote = sentence }).ClassifyAsync(pm, Ct)).Category);
        var invented = await With(new { category = "retry-storms", quote = "The vendor was hacked." }).ClassifyAsync(pm, Ct);
        Assert.Equal(("unclassified", "quote isn't in the root cause section"), (invented.Category, invented.Failure));
        Assert.Equal("unclassified", (await With(new { category = "network", quote = sentence }).ClassifyAsync(pm, Ct)).Category);
    }

    [Fact]
    public void PlanLevels_CostsEveryCoverBeforeACall()
    {
        var tree = new CommunityTree(new CommunityReportSet(Store().Communities, Store().Reports));
        var levels = GlobalLab.PlanLevels(tree, Prompts, new GlobalSearchOptions(), 1.3, "What were our recurring root causes?");
        Assert.Equal([0, 1], levels.Select(l => l.Level));
        Assert.Equal((3, 1, 1, 1), (levels[1].Reports, levels[1].Packed, levels[1].LowerBound, levels[1].Leaves));
    }
}
