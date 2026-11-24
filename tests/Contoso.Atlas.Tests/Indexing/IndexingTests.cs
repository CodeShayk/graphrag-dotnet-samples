using System.Text;
using System.Threading.Channels;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Contoso.Atlas.Core.Parsing;
using Contoso.Atlas.Core.Reports;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Contoso.Atlas.Indexer.Pipeline;
using Contoso.Atlas.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using Resolved = Contoso.Atlas.Core.Resolution;

namespace Contoso.Atlas.Tests.Indexing;

// Chapter 13: the file cache and its scopes, stage outputs and keys, the extract stage's channel, run records, the
// queue and worker, the corpus diff (v1.0 against v1.1), orphan candidates, graph changes and report reuse.
public sealed class IndexingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string PromptsDirectory = Path.Combine(AppContext.BaseDirectory, "prompts");

    private static string TempFolder() => Path.Combine(Path.GetTempPath(), "atlas-tests", Guid.NewGuid().ToString("N"));

    private static RunVersions Versions(string extraction = "extraction@v1", string digest = "500a1f067a9f") =>
        new("atlas-qwen3-8k", digest, "nomic-embed-text", "0a109f422b47", "0.40.15", "norm-v1", "chunker@v1",
            new Dictionary<string, string> { ["extraction"] = extraction, ["gleaning"] = "gleaning@v1", ["community-report"] = "community-report@v1" },
            new Dictionary<string, string> { ["OllamaSharp"] = "5.5.2" }, "Neo4j 5.26", null);

    private static Dictionary<string, string> Settings(int gleanings = 1, int parallelism = 2) => new()
    {
        ["Atlas:Chunking:Size"] = "600", ["Atlas:Chunking:Overlap"] = "100",
        ["Atlas:Extraction:Gleanings"] = gleanings.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Atlas:Llm:extraction:NumCtx"] = "8192",
        ["Atlas:Indexing:MaxDegreeOfParallelism"] = parallelism.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static TextUnit Unit(string id, string document = "DOC-ADR-0023", string text = "PaymentsGateway calls Fabrikam Payments.") =>
        new(id, document, 0, text, "h", 10, 0, ["Context"], null, null, "eng-all", "chunker@v1");

    // ---------------------------------------------------------------- Listing 13.3

    [Fact]
    public async Task FileCache_PersistsAcrossInstances_AndCountsHitsAndMisses()
    {
        var root = TempFolder();
        var first = new FileDistributedCache(root);
        Assert.Null(await first.GetAsync("k", Ct));
        await first.SetAsync("k", Encoding.UTF8.GetBytes("reply"), new DistributedCacheEntryOptions(), Ct);
        Assert.Equal((0L, 1L), first.Counts);

        var second = new FileDistributedCache(root);                // a new process after a crash
        Assert.Equal("reply", Encoding.UTF8.GetString((await second.GetAsync("k", Ct))!));
        Assert.Equal((1L, 0L), second.Counts);
        Assert.Equal(1, second.EntryCount());
        Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FileCache_RecordsTheScopeOnWritesAndReads_CreatingScopesFirst()
    {
        var cache = new FileDistributedCache(TempFolder());
        using (CacheScope.Begin("unit-a"))
            await cache.SetAsync("k", [1], new DistributedCacheEntryOptions(), Ct);
        using (CacheScope.Begin("unit-b"))                           // a renumbered unit's hit is indexed too
            await cache.GetAsync("k", Ct);
        await cache.GetAsync("k", Ct);                               // no scope: nothing recorded

        Assert.Single(cache.KeysInScope("unit-a"));
        Assert.Equal(cache.KeysInScope("unit-a"), cache.KeysInScope("unit-b"));
        Assert.Null(CacheScope.Current);

        Assert.Equal(1, cache.EvictScope("unit-a"));
        Assert.False(cache.HasScope("unit-a"));
        Assert.Null(await cache.GetAsync("k", Ct));                  // the entry is gone for every scope
        Assert.Equal(0, cache.EvictScope("unit-b"));                 // a line pointing at nothing is harmless
    }

    [Fact]
    public void FileCache_StartupDeletesOrphanedTempFiles()
    {
        var root = TempFolder();
        Directory.CreateDirectory(Path.Combine(root, "ab"));
        File.WriteAllText(Path.Combine(root, "ab", "abcd.1234.tmp"), "torn");
        var cache = new FileDistributedCache(root);
        Assert.Equal(1, cache.RemoveOrphanedTemporaryFiles());
        Assert.Equal(0, cache.EntryCount());
    }

    // ---------------------------------------------------------------- Listing 13.4

    [Fact]
    public async Task OnlyTheExtractionClient_PersistsToTheCacheFolder()
    {
        var folder = TempFolder();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Atlas:Indexing:CachePath"] = folder,
            ["Atlas:Models:Embedding"] = "nomic-embed-text",
            ["Atlas:Models:ExtractionModel"] = "atlas-qwen3-8k",
            ["Atlas:Models:AnsweringModel"] = "atlas-qwen3-16k",
            ["Atlas:Models:JudgeModel"] = "atlas-qwen3-16k",
            ["Atlas:Llm:extraction:NumCtx"] = "8192", ["Atlas:Llm:extraction:Timeout"] = "00:05:00", ["Atlas:Llm:extraction:Digest"] = "d",
            ["Atlas:Llm:answering:NumCtx"] = "16384", ["Atlas:Llm:answering:Timeout"] = "00:05:00", ["Atlas:Llm:answering:Digest"] = "d",
            ["Atlas:Llm:judge:NumCtx"] = "16384", ["Atlas:Llm:judge:Timeout"] = "00:05:00", ["Atlas:Llm:judge:Digest"] = "d",
        }).Build();
        var ollama = new FakeOllamaHandler();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddLogging();
        services.AddAtlasLlm(config);
        services.AddHttpClient("ollama").ConfigurePrimaryHttpMessageHandler(() => ollama);
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredKeyedService<IChatClient>("answering").GetResponseAsync("Who owns RouteOptimizer?", cancellationToken: Ct);
        Assert.Equal(0, provider.GetRequiredService<FileDistributedCache>().EntryCount());   // answers never reach disk
        await provider.GetRequiredKeyedService<IChatClient>("extraction").GetResponseAsync("prompt: lab@v1", cancellationToken: Ct);
        Assert.Equal(1, provider.GetRequiredService<FileDistributedCache>().EntryCount());
        Assert.Equal(2, provider.GetRequiredService<UsageCounter>().Totals.Calls);           // both reached the model
    }

    // ---------------------------------------------------------------- Listing 13.1 and the keys of Table 13.1

    [Fact]
    public async Task StageOutputs_RoundTrip_AndAReplayIgnoresExistingOnes()
    {
        var outputs = new FileStageOutputStore(TempFolder());
        await outputs.PutAsync("extract", "u1-abc", UnitExtraction.Quarantined("u1", "length", "raw"), Ct);
        Assert.True(await outputs.HasAsync("extract", "u1-abc", Ct));
        Assert.Equal("length", (await outputs.GetAsync<UnitExtraction>("extract", "u1-abc", Ct))!.Failure);
        Assert.Equal(["u1-abc"], outputs.KeysWithPrefix("extract", "u1-"));

        using (outputs.Ignore(["extract"]))
        {
            Assert.False(await outputs.HasAsync("extract", "u1-abc", Ct));             // the work is done again
            Assert.NotNull(await outputs.GetAsync<UnitExtraction>("extract", "u1-abc", Ct));
        }
        Assert.True(await outputs.HasAsync("extract", "u1-abc", Ct));
        await outputs.RemoveAsync("extract", "u1-abc", Ct);
        Assert.False(await outputs.HasAsync("extract", "u1-abc", Ct));
    }

    [Fact]
    public void ExtractionKey_StartsWithTheUnitId_AndChangesWithEveryInputItDependsOn()
    {
        var unit = Unit("0123456789abcdef");
        var key = StageKeys.Extraction(unit, new RunKeyInputs(Versions(), Settings()));
        Assert.StartsWith("0123456789abcdef-", key);
        Assert.Equal(key, StageKeys.Extraction(unit, new RunKeyInputs(Versions(), Settings())));
        Assert.NotEqual(key, StageKeys.Extraction(unit, new RunKeyInputs(Versions(extraction: "extraction@v2"), Settings())));
        Assert.NotEqual(key, StageKeys.Extraction(unit, new RunKeyInputs(Versions(digest: "bbbbbbbbbbbb"), Settings())));
        Assert.NotEqual(key, StageKeys.Extraction(unit, new RunKeyInputs(Versions(), Settings(gleanings: 0))));
        Assert.NotEqual(key, StageKeys.Extraction(unit with { ChunkerVersion = "chunker@v2" }, new RunKeyInputs(Versions(), Settings())));
        Assert.Equal(key, StageKeys.Extraction(unit, new RunKeyInputs(Versions(), Settings(parallelism: 8))));
    }

    [Fact]
    public void ChunkKey_IncludesTheAclGroup()
    {
        var doc = new Document("DOC-PM-2025-009", "postmortems/PM-2025-009.md", SourceFormat.Markdown, "t", null, "eng-all", "hash", [],
            new Dictionary<string, string>());
        var v = new RunKeyInputs(Versions(), Settings());
        Assert.NotEqual(StageKeys.Chunk(doc, v), StageKeys.Chunk(doc with { AclGroup = "fin-eng-restricted" }, v));
    }

    // ---------------------------------------------------------------- Listing 13.2

    private static (ExtractStage Stage, FakeChatClient Chat, FileStageOutputStore Outputs, IndexRunContext Run) ExtractSetup(
        IReadOnlyList<TextUnit> units, Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>? reply = null)
    {
        var chat = new FakeChatClient(reply ?? ((_, _) => FakeChatClient.Text("""{"entities":[],"relationships":[]}""", 300, 10)));
        var extractor = new EntityExtractor(chat, ExtractionPrompts.Load(PromptsDirectory),
            new TruncationProbe(Options.Create(new TruncationProbeOptions())), new TokenCounter(TiktokenTokenizer.CreateForModel("gpt-4o")),
            Options.Create(new ExtractionOptions { Gleanings = 0 }));
        var outputs = new FileStageOutputStore(TempFolder());
        var stage = new ExtractStage(extractor, outputs, Options.Create(new IndexingOptions { MaxDegreeOfParallelism = 2 }),
            ExtractionPrompts.Load(PromptsDirectory));
        var progress = new StageProgressTracker(new FileDistributedCache(TempFolder()), new UsageCounter());
        var run = new IndexRunContext("atlas-index-r1", "corpus", new RunKeyInputs(Versions(), Settings()), progress) { Units = units };
        return (stage, chat, outputs, run);
    }

    [Fact]
    public async Task ExtractStage_SkipsUnitsWithOutputs_AndStoresTheRest()
    {
        var units = Enumerable.Range(0, 6).Select(i => Unit($"u{i:D15}")).ToList();
        var (stage, chat, outputs, run) = ExtractSetup(units);
        foreach (var done in units.Take(2))                               // finished in an earlier attempt
            await outputs.PutAsync("extract", StageKeys.Extraction(done, run.Versions), UnitExtraction.Ok(done.Id, new([], []), []), Ct);

        run.Progress.Begin("extract", units.Count);
        await stage.RunAsync(run, Ct);
        run.Progress.End("extract");

        Assert.Equal("extraction@v1", stage.Version);
        Assert.InRange(chat.CallCount, 1, 4);                         // FakeChatClient records calls without a lock
        var p = run.Progress.Of("extract");
        Assert.Equal((6, 4, 2, 0), (p.Total, p.Done, p.Skipped, p.Quarantined));
        foreach (var unit in units)
            Assert.True(await outputs.HasAsync("extract", StageKeys.Extraction(unit, run.Versions), Ct));
    }

    [Fact]
    public async Task ExtractStage_AFailingConsumerFailsTheStage_WithoutHangingTheProducer()
    {
        var units = Enumerable.Range(0, 200).Select(i => Unit($"u{i:D15}")).ToList();   // more than the channel holds
        var (stage, _, _, run) = ExtractSetup(units, (_, _) => throw new HttpRequestException("no response"));
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => stage.RunAsync(run, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Contains("no response", failure.ToString());
    }

    // ---------------------------------------------------------------- run records and comparison (Listing 13.6)

    [Fact]
    public void Comparison_NamesTheFirstDifferingField_ComparesDictionariesByContent_AndIgnoresParallelism()
    {
        var recorded = Versions();
        Assert.Null(RunComparison.FirstDifference(recorded, Settings(), new RunConfiguration(Versions(), Settings(parallelism: 8))));
        Assert.Equal("Versions.Prompts[extraction]",
            RunComparison.FirstDifference(recorded, Settings(), new RunConfiguration(Versions(extraction: "extraction@v2"), Settings())));
        Assert.Equal("Versions.ChatDigest",
            RunComparison.FirstDifference(recorded, Settings(), new RunConfiguration(Versions(digest: "cccccccccccc"), Settings())));
        Assert.Equal("Settings[Atlas:Extraction:Gleanings]",
            RunComparison.FirstDifference(recorded, Settings(), new RunConfiguration(Versions(), Settings(gleanings: 0))));
    }

    private sealed class FixedConfiguration(RunConfiguration current) : IRunConfigurationSource
    {
        public RunConfiguration Current { get; set; } = current;
        public Task<RunConfiguration> CurrentAsync(CancellationToken ct) => Task.FromResult(Current);
    }

    // Chapter 19: the run store is the queue (no channel); the worker polls it.
    private static (IndexRunStore Store, FixedConfiguration Config, string Corpus) StoreSetup()
    {
        var config = new FixedConfiguration(new RunConfiguration(Versions(), Settings()));
        var corpusRoot = TempFolder();
        var corpus = Directory.CreateDirectory(Path.Combine(corpusRoot, "atlas-corpus-v1.0")).FullName;
        var store = new IndexRunStore(config,
            Options.Create(new IndexingOptions { RunsPath = TempFolder(), CorpusRoot = corpusRoot }), TimeProvider.System);
        return (store, config, corpus);
    }

    [Fact]
    public async Task Queue_OneRunWaits_AThirdIsRefused_AndARefusedStartWritesNoRecord()
    {
        var (store, _, corpus) = StoreSetup();
        var first = await store.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct);
        Assert.Equal("atlas-index-r1", first.Request!.RunId);
        Assert.Equal("atlas-corpus v1.0", (await store.GetAsync("atlas-index-r1", Ct))!.CorpusVersion);
        Assert.Equal(first.Request, (await store.GetAsync("atlas-index-r1", Ct))!.Request);   // the record carries its request
        Assert.Equal(first.Request, await store.NextQueuedAsync(Ct));

        var refused = await store.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct);   // r1 still waits in the store
        Assert.Equal(new QueueResult(null, null), refused);
        Assert.Single(await store.ListAsync(Ct));

        await store.BeginAttemptAsync("atlas-index-r1", Ct);                             // the worker takes r1
        Assert.Null(await store.NextQueuedAsync(Ct));
        var second = await store.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct);
        Assert.Equal("atlas-index-r2", second.Request!.RunId);
        Assert.True(await store.IsRunInFlightAsync(Ct));
    }

    [Fact]
    public async Task Resume_IsRefusedWhenAPromptVersionChanged_AndTheRunStaysResumable()
    {
        var (store, config, corpus) = StoreSetup();
        var request = (await store.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct)).Request!;
        await store.BeginAttemptAsync(request.RunId, Ct);
        await store.FinishAttemptAsync(request.RunId, IndexRunStatus.Interrupted, null, CancellationToken.None);

        config.Current = new RunConfiguration(Versions(extraction: "extraction@v2"), Settings());
        var refused = await store.TryQueueAsync(new StartIndexRun(ResumeRunId: request.RunId), Ct);
        Assert.Equal("Versions.Prompts[extraction]", refused.MismatchedField);
        Assert.Equal(IndexRunStatus.Interrupted, (await store.GetAsync(request.RunId, Ct))!.Status);

        config.Current = new RunConfiguration(Versions(), Settings(parallelism: 4));
        var resumed = await store.TryQueueAsync(new StartIndexRun(ResumeRunId: request.RunId), Ct);
        Assert.Equal(IndexRunMode.Resume, resumed.Request!.Mode);
        Assert.Equal(corpus, resumed.Request.CorpusPath);
        Assert.Equal(IndexRunStatus.Queued, (await store.GetAsync(request.RunId, Ct))!.Status);
    }

    [Fact]
    public async Task Startup_MarksAbandonedRunsInterrupted()
    {
        var (store, _, corpus) = StoreSetup();
        var request = (await store.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct)).Request!;
        await store.BeginAttemptAsync(request.RunId, Ct);              // the process dies here

        await store.MarkAbandonedAsInterruptedAsync(Ct);
        var record = (await store.GetAsync(request.RunId, Ct))!;
        Assert.Equal(IndexRunStatus.Interrupted, record.Status);
        Assert.NotNull(Assert.Single(record.Attempts).Ended);
    }

    // ---------------------------------------------------------------- Listing 13.5

    private sealed class ScriptedPipeline(Func<IndexRunRequest, CancellationToken, Task> run) : IndexPipeline
    {
        public override Task RunAsync(IndexRunRequest request, CancellationToken ct) => run(request, ct);
    }

    private static async Task<IndexRunRecord> RunWorkerAsync(Func<IndexRunRequest, CancellationToken, Task> pipeline,
        Func<IndexRunStore, IndexWorker, string, Task> whileRunning)
    {
        var (store, _, corpus) = StoreSetup();
        var worker = new IndexWorker(store, new ScriptedPipeline(pipeline),
            Options.Create(new ServingOptions { PollInterval = TimeSpan.FromMilliseconds(20) }), TimeProvider.System, NullLogger<IndexWorker>.Instance);
        await worker.StartAsync(Ct);
        var request = (await store.TryQueueAsync(new StartIndexRun(Corpus: corpus), Ct)).Request!;
        await whileRunning(store, worker, request.RunId);
        for (int i = 0; i < 200 && (await store.GetAsync(request.RunId, Ct))!.Status is IndexRunStatus.Queued or IndexRunStatus.Running; i++)
            await Task.Delay(25, Ct);
        await worker.StopAsync(CancellationToken.None);
        return (await store.GetAsync(request.RunId, Ct))!;
    }

    [Fact]
    public async Task Worker_CompletesFailsAndCancels_AndAlwaysWritesTheFinalStatus()
    {
        var completed = await RunWorkerAsync((_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask);
        Assert.Equal(IndexRunStatus.Completed, completed.Status);

        var failed = await RunWorkerAsync((_, _) => throw new InvalidOperationException("extract failed"), (_, _, _) => Task.CompletedTask);
        Assert.Equal(IndexRunStatus.Failed, failed.Status);
        Assert.Equal("extract failed", failed.Attempts[^1].Error);

        var started = new TaskCompletionSource();
        var cancelled = await RunWorkerAsync(async (_, ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); },
            async (store, _, runId) => { await started.Task; Assert.True(store.Cancel(runId)); });
        Assert.Equal(IndexRunStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task Worker_HostShutdownEndsTheRunInterrupted()
    {
        var started = new TaskCompletionSource();
        var interrupted = await RunWorkerAsync(async (_, ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); },
            async (_, worker, _) => { await started.Task; await worker.StopAsync(CancellationToken.None); });
        Assert.Equal(IndexRunStatus.Interrupted, interrupted.Status);
    }

    // ---------------------------------------------------------------- Listing 13.8

    private static Document Doc(string id, string hash, string acl = "eng-all") =>
        new(id, id, SourceFormat.Markdown, id, null, acl, hash, [], new Dictionary<string, string>());

    [Fact]
    public void Diff_SeparatesAddedChangedAclChangedDeletedAndUnchanged()
    {
        var previous = new Dictionary<string, DocumentFingerprint>
        {
            ["DOC-A"] = new("1", "eng-all"), ["DOC-B"] = new("2", "eng-all"), ["DOC-C"] = new("3", "eng-all"), ["DOC-D"] = new("4", "eng-all"),
        };
        var diff = CorpusDiff.Compare(previous, [Doc("DOC-A", "1"), Doc("DOC-B", "2b"), Doc("DOC-C", "3", "fin-eng-restricted"), Doc("DOC-E", "5")]);
        Assert.Equal(["DOC-E"], diff.Added.Select(d => d.Id));
        Assert.Equal(["DOC-B", "DOC-C"], diff.Changed.Select(d => d.Id));
        Assert.Equal(["DOC-C"], diff.AclChanged);                    // same content hash, new access label
        Assert.Equal(["DOC-D"], diff.Deleted);
        Assert.Equal(1, diff.Unchanged);
    }

    [Fact]
    public async Task Diff_CorpusV11AgainstV10_SixAddedThreeChangedWiki0311Deleted()
    {
        var parser = new CorpusParser();
        var v10 = await parser.ParseAsync(Path.Combine(AppContext.BaseDirectory, "corpus", "atlas-corpus-v1.0"), Ct);
        var v11 = await parser.ParseAsync(Path.Combine(AppContext.BaseDirectory, "corpus", "atlas-corpus-v1.1"), Ct);
        var diff = CorpusDiff.Compare(CorpusDiff.Manifest(v10.Documents), v11.Documents);

        Assert.Equal(["DOC-ADR-0052", "DOC-ADR-0053", "DOC-HO-2026-W03", "DOC-HO-2026-W07", "DOC-WIKI-0463", "DOC-WIKI-0471"],
            diff.Added.Select(d => d.Id).Order(StringComparer.Ordinal));
        Assert.Equal(["DOC-ADR-0050", "DOC-HO-2025-W47", "DOC-WIKI-0390"], diff.Changed.Select(d => d.Id).Order(StringComparer.Ordinal));
        Assert.Empty(diff.AclChanged);
        Assert.Equal(["DOC-WIKI-0311"], diff.Deleted);
        Assert.Equal(v10.Documents.Count - 4, diff.Unchanged);
        Assert.Equal(0, v11.Report.Failed);
    }

    [Fact]
    public void CorpusVersion_IsReadFromTheFolderName()
    {
        Assert.Equal("atlas-corpus v1.1", IndexRunStore.CorpusVersionOf("corpus/atlas-corpus-v1.1/"));
    }

    // ---------------------------------------------------------------- Listing 13.9 and Section 13.5

    private static Resolved.GraphEntity RE(string id, string description = "d", params string[] units) =>
        new(id, id, id[..id.IndexOf(':')].ToUpperInvariant(), description, [id], 1, ["eng-all"], false,
            units.Length == 0 ? ["u1"] : units, ["DOC-X"], 1);

    private static Resolved.GraphRelationship RR(string s, string t, double weight = 1, params string[] units) =>
        new(s, t, "", "d", weight, units.Length == 0 ? ["u1"] : units, ["eng-all"], false);

    [Fact]
    public void OrphanCandidates_KeepOnlyWhatTheNewGraphNoLongerSupports()
    {
        var candidates = new OrphanCandidates();
        candidates.Add(new DeletionResult("DOC-WIKI-0311", ["u9"], ["service:shipment-tracker", "team:cx"],
            [new RelationshipKey("service:shipment-tracker", "team:cx", "")]));
        candidates.Add(new DeletionResult("DOC-WIKI-0390", ["u3"], ["team:cx"], []));    // duplicates are merged
        var after = new Resolved.ResolvedGraph([RE("team:cx")], [], 0);

        var orphans = candidates.NotIn(after);
        Assert.Equal(["service:shipment-tracker"], orphans.OrphanedEntityIds);
        Assert.Single(orphans.OrphanedRelationships);
        Assert.Equal(["DOC-WIKI-0311", "DOC-WIKI-0390"], candidates.Documents);
    }

    [Fact]
    public void GraphChanges_MarkResummarizedRemovedAndReweightedEndpointsDirty()
    {
        var before = new Resolved.ResolvedGraph(
            [RE("service:a"), RE("service:b"), RE("service:c"), RE("service:gone")],
            [RR("service:a", "service:b", 2), RR("service:c", "service:gone")], 0);
        var after = new Resolved.ResolvedGraph(
            [RE("service:a", "new summary"), RE("service:b"), RE("service:c"), RE("service:new")],
            [RR("service:a", "service:b", 1)], 0);

        var changes = GraphChanges.Between(before, after);
        Assert.Equal(["service:new"], changes.AddedEntities);
        Assert.Equal(["service:gone"], changes.RemovedEntities);
        Assert.Equal(["service:a"], changes.ResummarizedEntities);
        Assert.Equal(["service:a", "service:b", "service:c", "service:gone", "service:new"], changes.DirtyEntities);
        Assert.Contains("service:x", changes.WithDirtyEntities(["service:x"]).DirtyEntities);
    }

    [Fact]
    public void OrphanStatements_ReCheckProvenanceInsideTheDelete()
    {
        Assert.Contains("WHERE size(r.textUnitIds) = 0", Neo4jGraphStore.RemoveOrphanRelationshipsCypher);
        Assert.Contains("WHERE NOT EXISTS { MATCH (:TextUnit)-[:MENTIONS]->(e) }", Neo4jGraphStore.RemoveOrphanEntitiesCypher);
        Assert.Contains("DETACH DELETE e", Neo4jGraphStore.RemoveOrphanEntitiesCypher);
        Assert.Contains("USING unnest(@sources, @targets, @kinds) AS o(source_id, target_id, kind)", PostgresGraphStore.RemoveOrphansSql);
        Assert.Contains("), rels AS (", PostgresGraphStore.RemoveOrphansSql);
        Assert.Contains("DELETE FROM relationships r USING gone WHERE r.source_id = gone.id OR r.target_id = gone.id", PostgresGraphStore.RemoveOrphansSql);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM communities c WHERE c.id = r.community_id)", PostgresGraphStore.SweepOrphansSql);
        Assert.Contains("NOT EXISTS { MATCH (:Community)-[:HAS_REPORT]->(r) }", Neo4jGraphStore.SweepReportsCypher);
    }

    // ---------------------------------------------------------------- Listing 13.12

    private static GraphCommunity C(string id, int level, string? parent, params string[] members) => new(id, level, parent, members);

    private static CommunityReport Report(GraphCommunity c, string prompt = "community-report@v1") =>
        new(c.Id, c.Level, $"Report {c.Id}", "s", 5, "e", [], [], [], [], CitationResolver.MembershipHash(c.EntityIds), prompt);

    [Fact]
    public void Planner_ReusesByMembershipUnderTheNewId_AndRetiresVanishedIds()
    {
        var old = new[] { C("c0", 0, null, "a", "b", "c"), C("c0.0", 1, "c0", "a", "b"), C("c1", 0, null, "x") };
        var renumbered = new[] { C("c5", 0, null, "a", "b", "c"), C("c5.1", 1, "c5", "a", "b") };
        var plan = ReportPlanner.Plan(renumbered, [.. old.Select(o => Report(o))], new HashSet<string>(), "community-report@v1");

        Assert.Equal(["c5.1", "c5"], plan.Reuse.Select(r => r.CommunityId));
        Assert.Equal("Report c0", plan.Reuse.Single(r => r.CommunityId == "c5").Title);
        Assert.Empty(plan.Regenerate);
        Assert.Equal(["c0", "c0.0", "c1"], plan.RetireIds);
    }

    [Fact]
    public void Planner_ADirtyLeafRegeneratesItsAncestorChain_AndAPromptBumpRegeneratesEverything()
    {
        var tree = new[] { C("c0", 0, null, "a", "b", "c", "d"), C("c0.0", 1, "c0", "a", "b"), C("c0.1", 1, "c0", "c", "d") };
        var stored = tree.Select(c => Report(c)).ToList();

        var plan = ReportPlanner.Plan(tree, stored, new HashSet<string> { "a" }, "community-report@v1");
        Assert.Equal(["c0.0", "c0"], plan.Regenerate.Select(c => c.Id));
        Assert.Equal(["c0.1"], plan.Reuse.Select(r => r.CommunityId));

        var bumped = ReportPlanner.Plan(tree, stored, new HashSet<string>(), "community-report@v2");
        Assert.Empty(bumped.Reuse);
        Assert.Equal(3, bumped.Regenerate.Count);
    }

    [Fact]
    public void Planner_AParentNeverInheritsAChildReportWithTheSameMembers()
    {
        var child = C("c0.0", 1, "c0", "a", "b");
        var parent = C("c0", 0, null, "a", "b");
        var plan = ReportPlanner.Plan([parent, child], [Report(child)], new HashSet<string>(), "community-report@v1");
        Assert.Equal(["c0.0"], plan.Reuse.Select(r => r.CommunityId));
        Assert.Equal(["c0"], plan.Regenerate.Select(c => c.Id));
    }

    // ---------------------------------------------------------------- the erasure cascade

    [Fact]
    public async Task Erasure_RemovesADeletedDocumentsOutputsAndScopedCacheEntries()
    {
        var outputs = new FileStageOutputStore(TempFolder());
        var cache = new FileDistributedCache(TempFolder());
        var unit = Unit("aaaaaaaaaaaaaaaa", "DOC-WIKI-0311");
        var kept = Unit("bbbbbbbbbbbbbbbb", "DOC-WIKI-0390");
        await outputs.PutAsync("parse", "DOC-WIKI-0311-k", "doc", Ct);
        await outputs.PutAsync("chunk", "DOC-WIKI-0311-k", new List<TextUnit> { unit }, Ct);
        await outputs.PutAsync("chunk", "DOC-WIKI-0390-k", new List<TextUnit> { kept }, Ct);
        await outputs.PutAsync("extract", unit.Id + "-k", UnitExtraction.Ok(unit.Id, new([], []), []), Ct);
        using (CacheScope.Begin(unit.Id))
            await cache.SetAsync("reply", [1], new DistributedCacheEntryOptions(), Ct);

        await new ErasureCascade(outputs, cache, new IndexRunContextAccessor()).EvictAsync(["DOC-WIKI-0311"], Ct);

        Assert.Empty(outputs.KeysWithPrefix("parse", "DOC-WIKI-0311-"));
        Assert.Empty(outputs.KeysWithPrefix("chunk", "DOC-WIKI-0311-"));
        Assert.Empty(outputs.KeysWithPrefix("extract", unit.Id));
        Assert.Single(outputs.KeysWithPrefix("chunk", "DOC-WIKI-0390-"));
        Assert.False(cache.HasScope(unit.Id));
        Assert.Equal(0, cache.EntryCount());
        var record = await outputs.GetAsync<ErasureRecord>("erasure", "DOC-WIKI-0311", Ct);
        Assert.Equal((1, 3, 1), (record!.TextUnitIds.Count, record.StageOutputs, record.CacheEntries));
    }

    [Fact]
    public void Progress_CountsCacheDeltasPerStage_AndCarriesEarlierAttempts()
    {
        var cache = new FileDistributedCache(TempFolder());
        var earlier = new Dictionary<string, StageProgress> { ["extract"] = new(10, 4, 0, 0, 1, 4, 100, 10) };
        var progress = new StageProgressTracker(cache, new UsageCounter(), earlier);
        progress.Begin("extract", 10);
        cache.Get("missing");                                         // one miss during this attempt
        progress.Skipped("extract", 4);
        progress.Completed("extract", UnitExtraction.Quarantined("u", "length", ""));
        progress.End("extract");
        cache.Get("missing");                                         // after the stage: not counted

        var p = progress.Of("extract");
        Assert.Equal((10, 1, 4, 1), (p.Total, p.Done, p.Skipped, p.Quarantined));
        Assert.Equal((1L, 5L, 100L), (p.CacheHits, p.CacheMisses, p.InputTokens));
    }
}
