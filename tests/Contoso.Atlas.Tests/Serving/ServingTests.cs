using System.Net.ServerSentEvents;
using System.Text.RegularExpressions;
using Contoso.Atlas.Api;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Embeddings;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Resolution;
using Contoso.Atlas.Core.Search;
using Contoso.Atlas.Core.Search.Hybrid;
using Contoso.Atlas.Core.Search.Local;
using Contoso.Atlas.Core.Search.Quality;
using Contoso.Atlas.Core.Search.Routing;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Labs;
using Contoso.Atlas.Labs.Chapter19;
using Contoso.Atlas.Tests.Fakes;
using Contoso.Atlas.Tests.Search;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using NeighbourhoodExpander = Contoso.Atlas.Core.Search.Local.NeighbourhoodExpander;

namespace Contoso.Atlas.Tests.Serving;

// Chapter 19: the slot gate, the batch window and the GPU schedule, query leases, the run store as the queue with a
// cancellation flag, sentence streaming through the gate, the answer cache key, and the stream end to end.
public sealed class ServingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TokenCounter Counter = new(TiktokenTokenizer.CreateForModel("gpt-4o"));
    private static readonly string PromptsDirectory = Path.Combine(AppContext.BaseDirectory, "prompts");
    private static readonly AliasTable Aliases = AliasTable.Load(Path.Combine(TestCorpus.Root, "aliases.json"));

    private static string TempFolder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "atlas-serving-" + Guid.NewGuid().ToString("N"))).FullName;

    // ---------------------------------------------------------------- Listing 19.1

    private sealed class SlowClient : IChatClient
    {
        private int _inFlight;
        public int MaxInFlight;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref MaxInFlight, now);
            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref _inFlight);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref MaxInFlight, now);
            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref _inFlight);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task SlotGate_AdmitsAtMostItsSlots_ForPlainAndStreamingCalls_AndReleasesOnCancellation()
    {
        var inner = new SlowClient();
        var gates = new SlotGates(Options.Create(new ServingOptions { SlotsPerModel = 2 }));
        var client = new SlotGateChatClient(inner, gates.For("atlas-qwen3-16k"));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.GetResponseAsync("q", cancellationToken: Ct)));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ => { await foreach (var u in client.GetStreamingResponseAsync("q", cancellationToken: Ct)) { } }));
        Assert.Equal(2, inner.MaxInFlight);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync("q", cancellationToken: cancelled.Token));
        Assert.Equal(2, gates.For("atlas-qwen3-16k").CurrentCount);                     // nothing leaked
        Assert.Same(gates.For("atlas-qwen3-16k"), gates.For("atlas-qwen3-16k"));       // one gate per model
        Assert.NotSame(gates.For("atlas-qwen3-16k"), gates.For("atlas-judge-16k"));
    }

    // ---------------------------------------------------------------- Listing 19.2

    [Theory]
    [InlineData("19:00-07:00", 20, 0, true)]
    [InlineData("19:00-07:00", 2, 0, true)]
    [InlineData("19:00-07:00", 7, 0, false)]
    [InlineData("19:00-07:00", 12, 0, false)]
    [InlineData("09:00-17:00", 12, 0, true)]
    [InlineData("09:00-17:00", 17, 0, false)]
    [InlineData("always", 12, 0, true)]
    public void BatchWindow_MayCrossMidnight(string window, int hour, int minute, bool expected) =>
        Assert.Equal(expected, ServingOptions.InWindow(window, new TimeOnly(hour, minute)));

    [Fact]
    public void BatchWindow_RejectsAMalformedSetting() =>
        Assert.Throws<FormatException>(() => ServingOptions.InWindow("evenings", new TimeOnly(20, 0)));

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FixedConfig : IRunConfigurationSource
    {
        public Task<RunConfiguration> CurrentAsync(CancellationToken ct) => Task.FromResult(new RunConfiguration(
            new RunVersions("m", "d", "e", "ed", "0.40.15", "norm-v1", "chunker@v1", new Dictionary<string, string>(),
                new Dictionary<string, string>(), "5.26", null), new Dictionary<string, string>()));
    }

    private static IndexRunStore Runs(string folder, TimeProvider time, string? corpusRoot = null) =>
        new(new FixedConfig(), Options.Create(new IndexingOptions { RunsPath = folder, CorpusRoot = corpusRoot ?? folder }), time);

    [Fact]
    public async Task GpuSchedule_WaitsOutsideTheWindow_AndForTheQuietPeriodAfterTheLastLeaseRenewal()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 3, 2, 21, 0, 0, TimeSpan.Zero));   // inside 19:00-07:00 (UTC here)
        var runs = Runs(TempFolder(), time);
        var options = Options.Create(new ServingOptions { PollInterval = TimeSpan.FromMilliseconds(10), QuietPeriod = TimeSpan.FromSeconds(60) });
        var schedule = new GpuSchedule(runs, options, time, NullLogger<GpuSchedule>.Instance);

        await schedule.WaitForGpuAsync(Ct);                                               // never leased: go
        await runs.RenewLeaseAsync(TimeSpan.FromSeconds(30), Ct);                         // a question is in flight
        var waiting = schedule.WaitForGpuAsync(Ct);
        await Task.Delay(50, Ct);
        Assert.False(waiting.IsCompleted);
        Assert.True(schedule.Paused);
        time.Now += TimeSpan.FromSeconds(59);
        await Task.Delay(50, Ct);
        Assert.False(waiting.IsCompleted);                                               // 59 s isn't quiet enough
        time.Now += TimeSpan.FromSeconds(2);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(schedule.Paused);

        time.Now = new DateTimeOffset(2026, 3, 3, 12, 0, 0, TimeSpan.Zero);               // noon: outside the window
        var noon = schedule.WaitForGpuAsync(Ct);
        await Task.Delay(50, Ct);
        Assert.False(noon.IsCompleted);
        time.Now = new DateTimeOffset(2026, 3, 3, 19, 0, 0, TimeSpan.Zero);
        await noon.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task QueryLeases_RenewWhileHeld_AndTheLastRenewalOutlivesTheRelease()
    {
        var runs = Runs(TempFolder(), TimeProvider.System);
        var leases = new QueryLeases(runs, Options.Create(new ServingOptions { LeaseRenewal = TimeSpan.FromMilliseconds(20) }), NullLogger<QueryLeases>.Instance);
        Assert.Null(await runs.LastLeaseRenewalAsync(Ct));
        using (await leases.AcquireAsync(Ct))
        using (await leases.AcquireAsync(Ct))
        {
            Assert.Equal(2, leases.Held);
            var first = await runs.LastLeaseRenewalAsync(Ct);
            await Task.Delay(120, Ct);
            Assert.True(await runs.LastLeaseRenewalAsync(Ct) > first);                    // renewed while held
        }
        Assert.Equal(0, leases.Held);
        Assert.NotNull(await runs.LastLeaseRenewalAsync(Ct));                            // the quiet period counts from here
    }

    // ---------------------------------------------------------------- the run store as the queue

    [Fact]
    public async Task RunStore_ACancelFromAnotherProcessFlagsTheRecord_AndTheWorkerStopsTheRun()
    {
        var folder = TempFolder();
        var corpusRoot = TempFolder();
        var corpus = Directory.CreateDirectory(Path.Combine(corpusRoot, "atlas-corpus-v1.0")).FullName;
        var indexer = Runs(folder, TimeProvider.System, corpusRoot);
        var api = Runs(folder, TimeProvider.System, corpusRoot);                            // a second process on the same folder
        var started = new TaskCompletionSource();
        var worker = new IndexWorker(indexer, new ScriptedPipeline(async (_, ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); }),
            Options.Create(new ServingOptions { PollInterval = TimeSpan.FromMilliseconds(20) }), TimeProvider.System, NullLogger<IndexWorker>.Instance);
        await worker.StartAsync(Ct);
        var queued = (await api.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct)).Request!;   // the API writes a Queued record
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);                                // the worker polled it up
        Assert.True(await api.RequestCancelAsync(queued.RunId, Ct));
        IndexRunRecord? record = null;
        for (int i = 0; i < 200; i++)
        {
            record = await api.GetAsync(queued.RunId, Ct);
            if (record!.Status == IndexRunStatus.Cancelled) break;
            await Task.Delay(25, Ct);
        }
        await worker.StopAsync(CancellationToken.None);
        Assert.Equal(IndexRunStatus.Cancelled, record!.Status);
        Assert.False(await api.RequestCancelAsync(queued.RunId, Ct));                           // ended: nothing to cancel
        Assert.Equal(queued.RunId, await api.LatestCompletedRunIdAsync(Ct) ?? queued.RunId);
    }

    private sealed class ScriptedPipeline(Func<IndexRunRequest, CancellationToken, Task> run) : IndexPipeline
    {
        public override Task RunAsync(IndexRunRequest request, CancellationToken ct) => run(request, ct);
    }

    // ---------------------------------------------------------------- Listing 19.4's pieces

    [Fact]
    public void SentenceBuffer_ReleasesWholeSentences_KeepsALateCitation_AndFlushesTheRest()
    {
        var buffer = new SentenceBuffer();
        Assert.Empty(buffer.Append("PaymentsGateway calls Fabrikam "));
        Assert.Empty(buffer.Append("directly [R2]."));                                    // the next visible character hasn't arrived
        Assert.Equal(["PaymentsGateway calls Fabrikam directly [R2]."], buffer.Append(" RefundWorker does too."));
        Assert.Empty(buffer.Append(" [S1]"));                                              // a handle after the full stop stays
        Assert.Equal(["RefundWorker does too. [S1]"], buffer.Append("\nBillingService"));
        Assert.Equal(["BillingService breaks [R3]"], buffer.Append(" breaks [R3]") .Concat(buffer.Flush()));
        Assert.Empty(buffer.Append(null));
    }

    [Fact]
    public void StreamingGate_ChecksOneSentenceAtATime_AndSumsTheCounters()
    {
        var gate = new StreamingGate(new CitationGate(new AliasAnchorExtractor(Aliases)));
        var supplied = new Dictionary<string, string> { ["R2"] = "R2 | PaymentsGateway -> Fabrikam Payments | direct" };
        Assert.True(gate.CheckSentence("PaymentsGateway calls Fabrikam [R2].", supplied).Kept);
        Assert.False(gate.CheckSentence("BillingService breaks [R2].", supplied).Kept);
        Assert.False(gate.CheckSentence("Nothing cited.", supplied).Kept);
        Assert.False(gate.CheckSentence("Invented [R9].", supplied).Kept);
        Assert.Equal(new GateCounters(1, 1, 1, 0, 1), gate.Counts);
    }

    [Fact]
    public void Finish_RefusesWhenNothingSurvived_AndMarksASuspectProbeAfterTheFact()
    {
        var prepared = new PreparedAnswer
        {
            Mode = "local", Messages = [new ChatMessage(ChatRole.User, "x")], SearchedDocuments = ["DOC-ADR-0023"], Seeds = ["vendor:fabrikam-payments"],
            EstimatedTokens = 3000, Probe = new TruncationProbe(Options.Create(new TruncationProbeOptions())),
            Resolve = text => new AnswerResolution(text, [new Citation("R2", "DOC-ADR-0023", [], null, null)]),
        };
        var refused = prepared.Finish([], GateCounters.None);
        Assert.True(refused.Refused);
        Assert.Equal(AskService.RefusalLine, refused.Text);
        Assert.Equal(["DOC-ADR-0023"], refused.Footer.SearchedDocuments);
        Assert.True(refused.ProbeSuspect);                                                 // no usage arrived at all

        prepared.Observe(new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 3100 })] });
        prepared.IndexInFlight = true;
        var done = prepared.Finish(["PaymentsGateway calls Fabrikam [R2]."], new GateCounters(1, 0, 0, 0, 0));
        Assert.False(done.Refused);
        Assert.False(done.ProbeSuspect);
        Assert.Equal(new Dictionary<string, string> { ["R2"] = "DOC-ADR-0023" }, done.Footer.Citations);
        Assert.True(done.Footer.IndexInFlight);
    }

    // ---------------------------------------------------------------- Listing 19.8

    [Fact]
    public void AnswerCacheKey_NormalizesTheQuestion_AndEveryFieldChangesTheKey()
    {
        var key = AnswerCacheKey.For("If Fabrikam goes down?", AccessScope.Operator, "local", "atlas-index-r1", "abc123", "local-answer@v1");
        Assert.Matches("^[0-9a-f]{64}$", key);
        Assert.Equal(key, AnswerCacheKey.For("  if fabrikam   GOES down? ", AccessScope.Of("fin-eng-restricted", "eng-all"), "local", "atlas-index-r1", "abc123", "local-answer@v1"));
        Assert.NotEqual(key, AnswerCacheKey.For("If Fabrikam goes down?", AccessScope.EngAll, "local", "atlas-index-r1", "abc123", "local-answer@v1"));
        Assert.NotEqual(key, AnswerCacheKey.For("If Fabrikam goes down?", AccessScope.Operator, "global", "atlas-index-r1", "abc123", "local-answer@v1"));
        Assert.NotEqual(key, AnswerCacheKey.For("If Fabrikam goes down?", AccessScope.Operator, "local", "atlas-index-r2", "abc123", "local-answer@v1"));
        Assert.NotEqual(key, AnswerCacheKey.For("If Fabrikam goes down?", AccessScope.Operator, "local", "atlas-index-r1", "def456", "local-answer@v1"));
        Assert.NotEqual(key, AnswerCacheKey.For("If Fabrikam goes down?", AccessScope.Operator, "local", "atlas-index-r1", "abc123", "local-answer@v2"));
    }

    private sealed class Monitor(LlmClientSettings settings) : IOptionsMonitor<LlmClientSettings>
    {
        public LlmClientSettings CurrentValue => settings;
        public LlmClientSettings Get(string? name) => settings;
        public IDisposable? OnChange(Action<LlmClientSettings, string?> listener) => null;
    }

    private static AnswerCache Cache() => new(new Monitor(new LlmClientSettings { Model = "atlas-qwen3-16k", Digest = "abc123" }));

    [Fact]
    public void AnswerCache_KeepsScopesApart_AndClearEmptiesIt()
    {
        using var cache = Cache();
        var final = new FinalAnswer("PaymentsGateway breaks [R2].", [new Citation("R2", "DOC-ADR-0023", [], null, null)], GateCounters.None,
            false, false, false, [], []);
        cache.Store("q1", AccessScope.Operator, "local", final);
        Assert.True(cache.TryGet("q1", AccessScope.Operator, "local", out var hit));
        Assert.Equal(final.Text, hit.Text);
        Assert.False(cache.TryGet("q1", AccessScope.EngAll, "local", out _));             // Priya's answer never reaches Samir
        cache.IndexRunId = "atlas-index-r2";
        Assert.False(cache.TryGet("q1", AccessScope.Operator, "local", out _));
        cache.IndexRunId = "none";
        cache.Clear();
        Assert.False(cache.TryGet("q1", AccessScope.Operator, "local", out _));
    }

    [Fact]
    public void TestUsers_SamirHoldsOnlyEngAll_TheOthersAreOperators()
    {
        Assert.False(TestUsers.ScopeOf("samir").IsOperator);
        Assert.True(TestUsers.ScopeOf("priya").IsOperator);
        Assert.True(TestUsers.ScopeOf("tomas").IsOperator);
        Assert.Equal(["eng-all"], AccessScope.From(TestUsers.Principal("samir")).Groups);
        Assert.Empty(AccessScope.From(new System.Security.Claims.ClaimsPrincipal()).Groups);   // unauthenticated: no group
    }

    // ---------------------------------------------------------------- the stream end to end

    private sealed class Serving(string id) : IServingRun
    {
        public Task<string> CurrentRunIdAsync(CancellationToken ct) => Task.FromResult(id);
    }

    private static (AskStream Stream, FakeChatClient Chat, IndexRunStore Runs) Stream(AnswerCache cache, Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> reply, IndexRunStore? runs = null)
    {
        var store = SearchWorld.Store();
        var embedder = new FakeEmbeddingGenerator();
        var index = SearchWorld.Vectors(store, embedder);
        var atlas = Options.Create(new AtlasOptions());
        var chat = new FakeChatClient(reply);
        var probe = new TruncationProbe(Options.Create(new TruncationProbeOptions()));
        var seeds = new SeedFinder(embedder, new EmbeddingInputs(Counter, Options.Create(new EmbeddingOptions())), index, Aliases,
            new EmbeddingOptions().Space, atlas, NullLogger<SeedFinder>.Instance);
        var prompt = LocalPrompt.Load(PromptsDirectory, new DateOnly(2026, 3, 2));
        var local = new LocalSearch(seeds, new NeighbourhoodExpander(store, atlas), store, index, new LocalContextBuilder(Counter), prompt,
            new LocalAnswerer(chat, probe, Counter, prompt, atlas), Counter, atlas,
            new HybridRetriever(store, index, Options.Create(new HybridSearchOptions()), NullLogger<HybridRetriever>.Instance));
        runs ??= Runs(TempFolder(), TimeProvider.System);
        var router = new QuestionRouter(new RuleRouter(Aliases), new RouterClassifier(chat, RouterPrompt.Load(PromptsDirectory)), NullLogger<QuestionRouter>.Instance);
        var leases = new QueryLeases(runs, Options.Create(new ServingOptions()), NullLogger<QueryLeases>.Instance);
        return (new AskStream(router, [new LocalAskMode(local, atlas)], cache, chat, new CitationGate(new AliasAnchorExtractor(Aliases)),
            runs, leases, new Serving("atlas-index-r1"), probe, NullLogger<AskStream>.Instance), chat, runs);
    }

    private static async Task<List<SseItem<AskEvent>>> Events(AskStream stream, string question, AccessScope scope, string? mode = null)
    {
        var events = new List<SseItem<AskEvent>>();
        await foreach (var e in stream.RunAsync(new AskRequest(question), scope, mode, Ct)) events.Add(e);
        return events;
    }

    private static ChatResponse Q1Reply(IReadOnlyList<ChatMessage> m)
    {
        var adr = Regex.Match(m[0].Text!, @"(?m)^(S\d+) \| DOC-ADR-0023").Groups[1].Value;
        return FakeChatClient.Text($"PaymentsGateway calls Fabrikam Payments directly [{adr}]. BillingService breaks too [{adr}]. Page someone.", 3000);
    }

    [Fact]
    public async Task Stream_SendsTheRoute_OnlyGatedSentences_AndADoneFooter_ThenServesARepeatFromTheCache()
    {
        using var cache = Cache();
        var (stream, chat, runs) = Stream(cache, (m, _) => Q1Reply(m));
        var events = await Events(stream, "If Fabrikam Payments goes down, what breaks?", AccessScope.Operator);
        Assert.Equal(["route", "sentence", "done"], events.Select(e => e.EventType));
        Assert.Equal("local", ((RouteDecision)events[0].Data.Data!).Mode);
        Assert.StartsWith("PaymentsGateway calls Fabrikam Payments directly", events[1].Data.Text);
        var footer = (AnswerFooter)events[2].Data.Data!;
        Assert.Equal(2, footer.Dropped);                                                  // the unsupported and the uncited sentence
        Assert.Contains("DOC-ADR-0023", footer.Citations.Values);
        Assert.False(footer.IndexInFlight);
        Assert.NotNull(await runs.LastLeaseRenewalAsync(Ct));                             // the question held a query lease

        var calls = chat.CallCount;
        var (again, _, _) = Stream(cache, (m, _) => Q1Reply(m));
        var repeat = await Events(again, "If Fabrikam Payments goes down, what breaks?", AccessScope.Operator);
        Assert.Equal(["route", "cached"], repeat.Select(e => e.EventType));
        Assert.Equal(calls, chat.CallCount);
    }

    [Fact]
    public async Task Stream_AnswersDuringAnIndexRunAreFlaggedAndNotCached_AndANothingSurvivesAnswerIsARefusal()
    {
        using var cache = Cache();
        var corpusRoot = TempFolder();
        var corpus = Directory.CreateDirectory(Path.Combine(corpusRoot, "atlas-corpus-v1.0")).FullName;
        var runs = Runs(TempFolder(), TimeProvider.System, corpusRoot);
        await runs.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct);                   // a run is queued: in flight
        var (stream, _, _) = Stream(cache, (m, _) => Q1Reply(m), runs);
        var events = await Events(stream, "If Fabrikam Payments goes down, what breaks?", AccessScope.Operator);
        Assert.True(((AnswerFooter)events[^1].Data.Data!).IndexInFlight);
        Assert.False(cache.TryGet("If Fabrikam Payments goes down, what breaks?", AccessScope.Operator, "local", out _));

        var (refusing, _, _) = Stream(cache, (_, _) => FakeChatClient.Text("Everything breaks [S99].", 3000));
        var refusal = await Events(refusing, "If Fabrikam Payments goes down, what breaks?", AccessScope.Operator);
        Assert.Equal(["route", "refusal"], refusal.Select(e => e.EventType));
        Assert.NotEmpty(((AnswerFooter)refusal[^1].Data.Data!).SearchedDocuments);
    }

    [Fact]
    public async Task Stream_DeclinesAModeTheCallerMayNotUse_WithoutAModelCall()
    {
        using var cache = Cache();
        var (stream, chat, _) = Stream(cache, (m, _) => Q1Reply(m));
        var events = await Events(stream, "Anything", AccessScope.EngAll, "global");
        Assert.Equal(["route", "declined"], events.Select(e => e.EventType));
        Assert.Equal(0, chat.CallCount);
    }

    // ---------------------------------------------------------------- the lab client

    [Fact]
    public void Lab_ParsesDurations_AndNamesTheEndpoint()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), StreamLab.ParseDuration("5s"));
        Assert.Equal(TimeSpan.FromMilliseconds(500), StreamLab.ParseDuration("500ms"));
        Assert.Equal(TimeSpan.FromMinutes(2), StreamLab.ParseDuration("2m"));
        Assert.Equal(TimeSpan.FromSeconds(3), StreamLab.ParseDuration("3"));
        Assert.Throws<LabUsageException>(() => StreamLab.ParseDuration("soon"));
        Assert.Equal("/api/ask", StreamLab.Path(null));
        Assert.Equal("/api/ask/global", StreamLab.Path("global"));
        Assert.Equal("sentence: PaymentsGateway [R2].", StreamLab.Describe(new SseItem<string>("""{"kind":"sentence","text":"PaymentsGateway [R2]."}""", "sentence")));
        Assert.Equal("""route: {"mode":"local"}""", StreamLab.Describe(new SseItem<string>("""{"kind":"route","data":{"mode":"local"}}""", "route")));
    }
}
