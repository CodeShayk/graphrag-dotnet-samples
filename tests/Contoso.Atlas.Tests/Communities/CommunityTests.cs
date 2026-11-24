using Contoso.Atlas.Core.Communities;
using Contoso.Atlas.Core.Communities.InProcess;
using Contoso.Atlas.Core.Communities.Neo4j;
using Contoso.Atlas.Core.Storage;
using Contoso.Atlas.Core.Storage.Neo4j;
using Contoso.Atlas.Core.Storage.PostgreSql;
using Contoso.Atlas.Labs.Chapter11;
using Contoso.Atlas.Tests.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Tests.Communities;

// Chapter 11: modularity on Table 11.1's neighbourhood, the in-process Leiden (determinism, connectedness, planted
// structure, hubs), the hierarchy builder (size cap, ids, levels, oversized leaves), membership diffs, configuration
// and the store and GDS statements.
public sealed class CommunityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LeidenSettings Settings(int seed = 42, double resolution = 1.0, int maxSize = 10, HubPolicy? hubs = null) =>
        new(resolution, 0.01, seed, maxSize, hubs ?? new HubPolicy([], [], 0.25));

    // ---------------------------------------------------------------- Table 11.1

    private static readonly WeightedEdge[] Fabrikam =
    [
        new("service:payments-gateway", "vendor:fabrikam-payments", 1),
        new("service:refund-worker", "vendor:fabrikam-payments", 1),
        new("service:billing-service", "service:payments-gateway", 1),
        new("service:carrier-portal", "service:payments-gateway", 1),
        new("team:payments-platform", "service:payments-gateway", 1),
        new("team:finance-engineering", "service:refund-worker", 1),
        new("team:finance-engineering", "service:billing-service", 1),
    ];

    /// <summary>Q = Σ_c [ L_c / m − γ (d_c / 2m)² ] (Section 11.2).</summary>
    private static double Modularity(WeightedGraph g, IReadOnlyList<int> partition, double gamma)
    {
        double m = g.TwoM / 2, q = 0;
        foreach (var community in Enumerable.Range(0, g.NodeCount).GroupBy(i => partition[i]))
        {
            var members = community.ToHashSet();
            double inside = members.Sum(i => g.Neighbours(i).Where(n => members.Contains(n.Neighbour)).Sum(n => n.Weight)) / 2;
            double degree = members.Sum(g.Degree);
            q += inside / m - gamma * Math.Pow(degree / g.TwoM, 2);
        }
        return q;
    }

    private static int[] Partition(WeightedGraph g, params string[][] groups) =>
        [.. g.Ids.Select(id => Array.FindIndex(groups, group => group.Contains(id)))];

    private static readonly string[] Trio = ["service:payments-gateway", "service:carrier-portal", "team:payments-platform"];

    [Theory]
    [InlineData(0.5, 0.500, 0.459, 0.398)]
    [InlineData(1.0, 0.000, 0.204, 0.224)]
    public void Modularity_ReproducesTable111(double gamma, double all, double twoGroups, double threeGroups)
    {
        var g = WeightedGraph.FromEdges(Fabrikam);
        Assert.Equal(7, g.NodeCount);
        Assert.Equal(14, g.TwoM);

        Assert.Equal(all, Modularity(g, new int[7], gamma), 3);
        Assert.Equal(twoGroups, Modularity(g, Partition(g, [.. Trio, "vendor:fabrikam-payments"],
            ["team:finance-engineering", "service:refund-worker", "service:billing-service"]), gamma), 3);
        Assert.Equal(twoGroups, Modularity(g, Partition(g, Trio,
            ["vendor:fabrikam-payments", "team:finance-engineering", "service:refund-worker", "service:billing-service"]), gamma), 3);
        Assert.Equal(threeGroups, Modularity(g, Partition(g, Trio, ["vendor:fabrikam-payments", "service:refund-worker"],
            ["service:billing-service", "team:finance-engineering"]), gamma), 3);
    }

    [Fact]
    public void Leiden_OnTheFabrikamNeighbourhood_FindsAGoodConnectedPartitionButNotAlwaysTheBest()
    {
        var g = WeightedGraph.FromEdges(Fabrikam);
        var scores = new List<double>();
        foreach (var seed in new[] { 42, 7, 1, 2, 3 })
        {
            var labels = LeidenAlgorithm.Run(g, Settings(seed: seed), Ct);
            AssertConnected(g, labels);
            scores.Add(Modularity(g, labels, 1.0));
        }
        // A flat landscape: every seed lands at or above the two-group 0.204, and some seed finds Table 11.1's 0.224.
        Assert.All(scores, q => Assert.True(q >= 0.204 - 1e-3, $"Q = {q}"));
        Assert.Equal(0.224, scores.Max(), 3);
    }

    // ---------------------------------------------------------------- the in-process algorithm

    /// <summary>Planted structure: <paramref name="groups"/> cliques of <paramref name="size"/>, a ring of weak links between them.</summary>
    private static WeightedEdge[] Cliques(int groups, int size, double inside = 3, double between = 0.5)
    {
        var edges = new List<WeightedEdge>();
        string Id(int g, int i) => $"e:{g:D2}-{i:D2}";
        for (int g = 0; g < groups; g++)
        {
            for (int i = 0; i < size; i++)
                for (int j = i + 1; j < size; j++)
                    edges.Add(new WeightedEdge(Id(g, i), Id(g, j), inside));
            edges.Add(new WeightedEdge(Id(g, 0), Id((g + 1) % groups, 1), between));
        }
        return [.. edges];
    }

    /// <summary>A seeded random graph with community structure but plenty of noise, for determinism checks.</summary>
    private static WeightedEdge[] Noisy(int nodes, int seed)
    {
        var rng = new Random(seed);
        var edges = new List<WeightedEdge>();
        for (int i = 0; i < nodes; i++)
            for (int j = i + 1; j < nodes; j++)
            {
                bool sameBlock = i / 8 == j / 8;
                if (rng.NextDouble() < (sameBlock ? 0.6 : 0.04))
                    edges.Add(new WeightedEdge($"n:{i:D3}", $"n:{j:D3}", 1 + rng.Next(5)));
            }
        return [.. edges];
    }

    private static void AssertConnected(WeightedGraph g, IReadOnlyList<int> labels)
    {
        foreach (var community in Enumerable.Range(0, g.NodeCount).GroupBy(i => labels[i]))
        {
            var members = community.ToHashSet();
            var seen = new HashSet<int> { members.First() };
            var frontier = new Queue<int>(seen);
            while (frontier.TryDequeue(out var i))
                foreach (var (j, _) in g.Neighbours(i))
                    if (members.Contains(j) && seen.Add(j)) frontier.Enqueue(j);
            Assert.True(seen.SetEquals(members), $"community {community.Key} is disconnected");
        }
    }

    [Fact]
    public void Leiden_RecoversPlantedCliques()
    {
        var g = WeightedGraph.FromEdges(Cliques(groups: 5, size: 6));
        var labels = LeidenAlgorithm.Run(g, Settings(), Ct);

        Assert.Equal(5, labels.Distinct().Count());
        foreach (var clique in g.Ids.Select((id, i) => (Group: id[..4], Label: labels[i])).GroupBy(x => x.Group))
            Assert.Single(clique.Select(x => x.Label).Distinct());
    }

    [Fact]
    public void Leiden_IsRepeatableWithTheSameSeed()
    {
        var g = WeightedGraph.FromEdges(Noisy(80, seed: 3));
        var first = LeidenAlgorithm.Run(g, Settings(seed: 42), Ct);
        var second = LeidenAlgorithm.Run(g, Settings(seed: 42), Ct);
        Assert.Equal(first, second);

        // The input order of the edges doesn't matter either: ids are sorted ordinally before anything runs.
        var shuffled = WeightedGraph.FromEdges(Noisy(80, seed: 3).Reverse());
        Assert.Equal(first, LeidenAlgorithm.Run(shuffled, Settings(seed: 42), Ct));
    }

    [Theory]
    [InlineData(42)]
    [InlineData(7)]
    [InlineData(1234)]
    public void Leiden_ReturnsConnectedCommunities(int seed)
    {
        var g = WeightedGraph.FromEdges(Noisy(96, seed: seed));
        var labels = LeidenAlgorithm.Run(g, Settings(seed: seed), Ct);
        AssertConnected(g, labels);
        Assert.True(Modularity(g, labels, 1.0) > 0.3);
    }

    [Fact]
    public void Leiden_LabelsCommunitiesInTheOrderOfTheirSmallestMember()
    {
        var labels = LeidenAlgorithm.Run(WeightedGraph.FromEdges(Cliques(4, 5)), Settings(), Ct);
        var firstSeen = labels.Distinct().ToList();
        Assert.Equal(Enumerable.Range(0, firstSeen.Count), firstSeen);
    }

    [Fact]
    public void HigherResolution_GivesMoreCommunities()
    {
        var g = WeightedGraph.FromEdges(Noisy(64, seed: 11));
        int low = LeidenAlgorithm.Run(g, Settings(resolution: 0.3), Ct).Distinct().Count();
        int high = LeidenAlgorithm.Run(g, Settings(resolution: 3.0), Ct).Distinct().Count();
        Assert.True(high > low, $"γ 3.0 gave {high} communities, γ 0.3 gave {low}");
    }

    [Fact]
    public void Shuffled_IsASeededPermutation()
    {
        var a = LeidenAlgorithm.Shuffled(20, new Random(42));
        Assert.Equal(a, LeidenAlgorithm.Shuffled(20, new Random(42)));
        Assert.Equal(Enumerable.Range(0, 20), a.Order());
        Assert.NotEqual(Enumerable.Range(0, 20), a);
        Assert.Equal([0, 0, 1, 2, 1], LeidenAlgorithm.Renumber([7, 7, 3, 9, 3]));
    }

    [Fact]
    public void Aggregate_PreservesWeightedDegreesAndTwoM()
    {
        var g = WeightedGraph.FromEdges(Fabrikam);
        int[] refined = [.. g.Ids.Select(id => Trio.Contains(id) ? 0 : id.Contains("fabrikam") || id.Contains("refund") ? 1 : 2)];
        var (aggregate, map) = LeidenAlgorithm.Aggregate(g, refined);

        Assert.Equal(3, aggregate.NodeCount);
        Assert.Equal(g.TwoM, aggregate.TwoM);
        for (int c = 0; c < aggregate.NodeCount; c++)
            Assert.Equal(Enumerable.Range(0, g.NodeCount).Where(i => map[i] == c).Sum(g.Degree), aggregate.Degree(c));
        var trio = map[g.Ids.ToList().IndexOf("service:payments-gateway")];
        Assert.Equal(4, aggregate.Neighbours(trio).Single(n => n.Neighbour == trio).Weight);   // two inside edges, counted both ways
    }

    // ---------------------------------------------------------------- WeightedGraph

    [Fact]
    public void WeightedGraph_SortsIdsSumsParallelEdgesAndDropsSelfLoops()
    {
        var g = WeightedGraph.FromEdges(
        [
            new("b", "a", 1), new("a", "b", 2), new("c", "c", 5), new("c", "a", 0.5), new("d", "e", 0),
        ]);
        Assert.Equal(["a", "b", "c"], g.Ids);
        Assert.Equal([(1, 3.0), (2, 0.5)], g.Neighbours(0));
        Assert.Equal(3.5, g.Degree(0));
        Assert.Equal(7, g.TwoM);
        Assert.Equal(2, g.EdgeCount);

        var induced = g.Induced(["a", "b", "zz"]);
        Assert.Equal(["a", "b"], induced.Ids);
        Assert.Equal(6, induced.TwoM);
    }

    // ---------------------------------------------------------------- the in-process detector

    [Fact]
    public async Task InProcessDetector_LoadsOncePerBuildAndCutsScopesInMemory()
    {
        int loads = 0;
        var detector = new InProcessCommunityDetector((_, _) => { loads++; return Task.FromResult<IReadOnlyList<WeightedEdge>>(Cliques(3, 4)); });
        var settings = Settings();

        var all = await detector.PartitionAsync(null, settings, Ct);
        Assert.Equal(12, all.Count);
        var scope = all.Where(a => a.CommunityId == all[0].CommunityId).Select(a => a.EntityId).Append("e:99-99").ToList();
        var scoped = await detector.PartitionAsync(scope, settings, Ct);

        Assert.Equal(1, loads);
        Assert.Equal(scope.Order(StringComparer.Ordinal), scoped.Select(a => a.EntityId).Order(StringComparer.Ordinal));
        Assert.Single(scoped, a => a.EntityId == "e:99-99");   // a scoped member with no edge comes back alone
        Assert.Equal(12, detector.LoadedGraph!.NodeCount);
    }

    [Fact]
    public void Hubs_AreExcludedOrDownWeighted()
    {
        var hubs = new HubPolicy(["team:contoso-logistics"], ["service:payments-gateway"], 0.25);
        var edges = InProcessCommunityDetector.ApplyHubs(
        [
            new("service:refund-worker", "team:contoso-logistics", 4),
            new("service:billing-service", "service:payments-gateway", 4),
            new("service:refund-worker", "vendor:fabrikam-payments", 4),
        ], hubs);

        Assert.DoesNotContain(edges, e => e.A.Contains("contoso") || e.B.Contains("contoso"));
        Assert.Equal(1, edges.Single(e => e.B == "service:payments-gateway").Weight);
        Assert.Equal(4, edges.Single(e => e.B == "vendor:fabrikam-payments").Weight);
    }

    [Fact]
    public void ExcludingAStarHub_LetsTheThemesSeparate()
    {
        var edges = Cliques(3, 4, inside: 1, between: 0).Where(e => e.Weight > 0).ToList();
        var members = edges.SelectMany(e => new[] { e.A, e.B }).Distinct().ToList();
        edges.AddRange(members.Select(id => new WeightedEdge("team:contoso", id, 3)));
        var hubs = new HubPolicy(["team:contoso"], [], 0.25);

        var g = WeightedGraph.FromEdges(InProcessCommunityDetector.ApplyHubs(edges, hubs));
        Assert.Equal(3, LeidenAlgorithm.Run(g, Settings(hubs: hubs), Ct).Distinct().Count());
        Assert.DoesNotContain("team:contoso", g.Ids);
    }

    // ---------------------------------------------------------------- the hierarchy (Listing 11.8)

    /// <summary>A detector that answers from a table of scopes, keyed by the scope's first member ("" for the whole graph).</summary>
    private sealed class ScriptedDetector(Func<IReadOnlyList<string>?, IReadOnlyList<IReadOnlyList<string>>> groups) : ICommunityDetector
    {
        public List<IReadOnlyList<string>?> Calls { get; } = [];

        public Task<IReadOnlyList<CommunityAssignment>> PartitionAsync(IReadOnlyList<string>? scope, LeidenSettings settings, CancellationToken ct)
        {
            Calls.Add(scope);
            return Task.FromResult<IReadOnlyList<CommunityAssignment>>(
                [.. groups(scope).SelectMany((g, i) => g.Select(id => new CommunityAssignment(id, i, [])))]);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private static IReadOnlyList<string> Ids(string prefix, int count) =>
        [.. Enumerable.Range(0, count).Select(i => $"{prefix}{i:D2}")];

    [Fact]
    public async Task Hierarchy_SplitsEveryCommunityOverTheCapAndNumbersLevelsRootFirst()
    {
        var big = Ids("a", 14);
        var small = Ids("b", 3);
        var detector = new ScriptedDetector(scope => scope is null
            ? [small, big]
            : [scope.Take(6).ToList(), scope.Skip(6).ToList()]);
        var hierarchy = await new HierarchyBuilder(detector, NullLogger<HierarchyBuilder>.Instance).BuildAsync(Settings(), Ct);

        Assert.Equal(["c0", "c1", "c0.0", "c0.1"], hierarchy.Select(c => c.Id));        // groups ordered by first member
        Assert.Equal([0, 0, 1, 1], hierarchy.Select(c => c.Level));
        Assert.All(hierarchy, c => Assert.Equal(c.Level, CommunityIds.LevelOf(c.Id)));
        Assert.Equal("c0", hierarchy[2].ParentId);
        Assert.Equal(2, detector.Calls.Count);                                           // only the 14-entity root split

        foreach (var child in hierarchy.Where(c => c.ParentId is not null))
        {
            var parent = hierarchy.Single(c => c.Id == child.ParentId);
            Assert.Subset(parent.EntityIds.ToHashSet(), child.EntityIds.ToHashSet());
            Assert.True(child.EntityIds.Count < parent.EntityIds.Count);
        }
        Assert.Equal(small.Concat(big).Order(StringComparer.Ordinal), hierarchy.Where(c => c.Level == 0).SelectMany(c => c.EntityIds).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Hierarchy_KeepsACommunityThatWontSplitAsALoggedOversizedLeaf()
    {
        var star = Ids("s", 12);
        var logger = new CapturingLogger<HierarchyBuilder>();
        var hierarchy = await new HierarchyBuilder(new ScriptedDetector(scope => [scope ?? star]), logger).BuildAsync(Settings(), Ct);

        Assert.Equal(["c0"], hierarchy.Select(c => c.Id));
        Assert.Contains(logger.Warnings, w => w.Contains("c0 did not split"));
    }

    [Fact]
    public async Task Hierarchy_StopsAtTheDepthLimitAndLogsIt()
    {
        var logger = new CapturingLogger<HierarchyBuilder>();
        var detector = new ScriptedDetector(scope =>
        {
            var members = scope ?? Ids("d", 20);
            return [members.Take(members.Count - 1).ToList(), [members[^1]]];   // peels one member per level
        });
        var hierarchy = await new HierarchyBuilder(detector, logger).BuildAsync(Settings(), Ct);

        Assert.Equal(7, hierarchy.Max(c => c.Level));
        Assert.Contains(logger.Warnings, w => w.Contains("hit the depth limit"));
    }

    [Fact]
    public async Task Hierarchy_WithTheInProcessDetector_SplitsOversizedRootsIntoConnectedChildren()
    {
        // Two groups of ten, each two five-cliques joined by ten bridges; one weak link between the groups.
        var edges = new List<WeightedEdge>();
        string N(int group, int clique, int i) => $"e:{group}{clique}-{i}";
        for (int group = 0; group < 2; group++)
        {
            for (int clique = 0; clique < 2; clique++)
                for (int i = 0; i < 5; i++)
                    for (int j = i + 1; j < 5; j++) edges.Add(new(N(group, clique, i), N(group, clique, j), 1));
            for (int i = 0; i < 5; i++)
            {
                edges.Add(new(N(group, 0, i), N(group, 1, i), 1));
                edges.Add(new(N(group, 0, i), N(group, 1, (i + 1) % 5), 1));
            }
        }
        edges.Add(new(N(0, 0, 0), N(1, 0, 0), 0.1));

        var logger = new CapturingLogger<HierarchyBuilder>();
        var detector = new InProcessCommunityDetector((_, _) => Task.FromResult<IReadOnlyList<WeightedEdge>>(edges));
        var hierarchy = await new HierarchyBuilder(detector, logger).BuildAsync(Settings(maxSize: 5), Ct);

        Assert.Equal(["c0", "c1", "c0.0", "c0.1", "c1.0", "c1.1"], hierarchy.Select(c => c.Id));
        Assert.All(hierarchy.Where(c => c.Level == 0), c => Assert.Equal(10, c.EntityIds.Count));
        Assert.All(hierarchy.Where(c => c.Level == 1), c => Assert.Equal(5, c.EntityIds.Count));
        Assert.Empty(logger.Warnings);

        var g = WeightedGraph.FromEdges(edges);
        foreach (var community in hierarchy)
        {
            var induced = g.Induced(community.EntityIds);
            Assert.Equal(community.EntityIds.Count, induced.NodeCount);
            AssertConnected(induced, new int[induced.NodeCount]);
        }
    }

    [Fact]
    public async Task Hierarchy_LogsACliqueOverTheCapThatLeidenWontSplit()
    {
        var logger = new CapturingLogger<HierarchyBuilder>();
        var edges = Cliques(2, 7, inside: 1, between: 0.1);
        var detector = new InProcessCommunityDetector((_, _) => Task.FromResult<IReadOnlyList<WeightedEdge>>(edges));
        var hierarchy = await new HierarchyBuilder(detector, logger).BuildAsync(Settings(maxSize: 5), Ct);

        Assert.Equal(["c0", "c1"], hierarchy.Select(c => c.Id));
        Assert.Equal(2, logger.Warnings.Count(w => w.Contains("did not split")));
    }

    // ---------------------------------------------------------------- MembershipDiff (Listing 11.6)

    [Fact]
    public void WeightedBestMatch_IsOneForIdenticalRunsAndAHalfForASplit()
    {
        var ten = Ids("x", 10).ToHashSet();
        List<HashSet<string>> whole = [ten, ["y"]];
        List<HashSet<string>> split = [Ids("x", 5).ToHashSet(), ten.Except(Ids("x", 5)).ToHashSet(), ["y"]];

        Assert.Equal(1.0, MembershipDiff.WeightedBestMatch(whole, whole));
        Assert.Equal((0.5 * 10 + 1) / 11, MembershipDiff.WeightedBestMatch(whole, split), 12);
        Assert.Equal((0.5 * 10 + 1) / 11, MembershipDiff.WeightedBestMatch(split, whole), 12);
        Assert.Equal(1.0, MembershipDiff.WeightedBestMatch([], []));
    }

    [Fact]
    public void ByLevel_PairsLevelsAndReportsBothDirections()
    {
        GraphCommunity C(string id, params string[] members) => new(id, CommunityIds.LevelOf(id), id.Contains('.') ? id[..id.LastIndexOf('.')] : null, members);
        IReadOnlyList<GraphCommunity> a = [C("c0", "p", "q", "r", "s"), C("c0.0", "p", "q"), C("c0.1", "r", "s")];
        IReadOnlyList<GraphCommunity> b = [C("c0", "p", "q", "r", "s")];

        var levels = MembershipDiff.ByLevel(a, b);
        Assert.Equal(1.0, levels[0].AToB);
        Assert.Equal(1, levels[1].Level);
        Assert.Equal(0, levels[1].AToB);
        Assert.Equal(1.0, levels[1].BToA);    // nothing at level 1 in B: an empty side scores 1
    }

    [Fact]
    public void Inspect_PrintsExample111sShape()
    {
        IReadOnlyList<GraphCommunity> communities =
        [
            new("c0", 0, null, ["service:billing-service", "team:finance-engineering"]),
            new("c1", 0, null, ["service:carrier-portal", "service:payments-gateway", "team:payments-platform"]),
        ];
        var degree = new Dictionary<string, int> { ["service:payments-gateway"] = 4, ["service:carrier-portal"] = 1, ["team:payments-platform"] = 1 };
        var lines = HierarchySummary.Inspect(communities, 0, 5, degree);

        Assert.Equal("level 0 · 2 communities (top 5 by degree)", lines[0]);
        Assert.Equal("c1   3  service:payments-gateway, service:carrier-portal, team:payments-platform", lines[2]);
    }

    [Fact]
    public async Task ClusterRunFiles_RoundTripForDiff()
    {
        var path = Path.Combine(Path.GetTempPath(), $"atlas-run-{Guid.NewGuid():N}.json");
        try
        {
            IReadOnlyList<GraphCommunity> communities = [new("c0", 0, null, ["a", "b"]), new("c0.0", 1, "c0", ["a"])];
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(
                new ClusterRun("setup", Settings(), communities), Labs.LabCorpus.Json), Ct);
            var read = await ClusterLab.ReadRunAsync(path, Ct);
            Assert.Equal(communities.Select(c => (c.Id, c.Level, c.ParentId)), read.Select(c => (c.Id, c.Level, c.ParentId)));
            Assert.Equal(["a", "b"], read[0].EntityIds);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CommunityIds_SortNaturally()
    {
        Assert.Equal(["c2", "c3", "c3.0", "c3.1.0", "c10"],
            new[] { "c10", "c3.1.0", "c2", "c3.0", "c3" }.Order(CommunityIds.NaturalOrder));
        Assert.Equal(2, CommunityIds.LevelOf("c3.1.0"));
    }

    // ---------------------------------------------------------------- configuration and statements

    [Fact]
    public void ClusteringOptions_MapTheHubKeysOntoLeidenSettings()
    {
        var services = new ServiceCollection().AddAtlasGraphStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Atlas:Storage:Provider"] = "PostgreSql",
                ["Atlas:Storage:PostgreSql:ConnectionString"] = "Host=localhost",
                ["Atlas:Clustering:Resolution"] = "1.5",
                ["Atlas:Clustering:ExcludedEntityIds:0"] = "team:contoso-logistics",
                ["Atlas:Clustering:DownWeightedEntityIds:0"] = "concept:on-call",
            }).Build()).AddLogging().BuildServiceProvider();

        var settings = services.GetRequiredService<IOptions<ClusteringOptions>>().Value.ToSettings(seed: 7);
        Assert.Equal(new LeidenSettings(1.5, 0.01, 7, 10, settings.Hubs), settings);
        Assert.Equal(["team:contoso-logistics"], settings.Hubs.Excluded);
        Assert.Equal(["concept:on-call"], settings.Hubs.DownWeighted);
        Assert.Equal(0.25, settings.Hubs.Factor);
        Assert.IsType<InProcessCommunityDetector>(services.GetRequiredService<ICommunityDetector>());
        Assert.NotNull(services.GetRequiredService<HierarchyBuilder>());
    }

    [Fact]
    public void Neo4jRegistration_UsesTheGdsDetector()
    {
        var services = new ServiceCollection().AddAtlasGraphStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Atlas:Storage:Neo4j:User"] = "u", ["Atlas:Storage:Neo4j:Password"] = "p" }).Build())
            .BuildServiceProvider();
        Assert.IsType<GdsCommunityDetector>(services.GetRequiredService<ICommunityDetector>());
    }

    [Fact]
    public void GdsStatements_ProjectUndirectedSummedAndRunSingleThreaded()
    {
        var project = GdsCommunityDetector.ProjectCypher;
        Assert.Contains("WHERE a.id < b.id", project);
        Assert.Contains("sum(r.weight) AS w", project);
        Assert.Contains("$scope IS NULL OR (a.id IN $scope AND b.id IN $scope)", project);
        Assert.Contains("THEN $factor ELSE 1.0 END AS weight", project);
        Assert.Contains("undirectedRelationshipTypes: ['*']", project);
        Assert.Contains("ORDER BY a.id, b.id", project);

        var leiden = GdsCommunityDetector.LeidenCypher;
        Assert.Contains("includeIntermediateCommunities: true, concurrency: 1", leiden);
        Assert.Contains("gamma: $resolution, theta: $theta, randomSeed: $seed", leiden);
        Assert.Equal("atlas-entities-", GdsCommunityDetector.ProjectionPrefix);
    }

    [Fact]
    public void InProcessLoader_SumsUndirectedEdgesAndDropsExcludedHubs()
    {
        var sql = InProcessCommunityDetector.LoadGraphSql;
        Assert.Contains("LEAST(source_id, target_id)    AS a", sql);
        Assert.Contains("SUM(weight)                    AS w", sql);
        Assert.Contains("source_id <> ALL (@excluded)", sql);
        Assert.Contains("WHERE source_id <> target_id", sql);
    }

    [Fact]
    public void CommunityStatements_ReplaceInOneTransactionWithParentToChildLinks()
    {
        Assert.Contains(Neo4jGraphStore.Schema, s => s.Contains("FOR (c:Community) REQUIRE c.id IS UNIQUE"));
        Assert.Contains("MERGE (e)-[:IN_COMMUNITY]->(n)", Neo4jGraphStore.WriteCommunitiesCypher);
        Assert.Contains("RETURN count(*) AS memberships", Neo4jGraphStore.WriteCommunitiesCypher);
        Assert.Contains("MERGE (p)-[:PARENT_OF]->(child)", Neo4jGraphStore.WriteParentLinksCypher);
        Assert.Equal("MATCH (c:Community) DETACH DELETE c", Neo4jGraphStore.DeleteCommunitiesCypher);

        var schema = PostgresGraphStore.SchemaSql;
        Assert.Contains("parent_id text REFERENCES communities (id) ON DELETE CASCADE", schema);
        Assert.Contains("entity_id    text NOT NULL REFERENCES entities (id)    ON DELETE CASCADE", schema);
        Assert.Contains("CREATE INDEX IF NOT EXISTS community_members_entity ON community_members (entity_id);", schema);
    }

    // ---------------------------------------------------------------- live

    // ReplaceCommunitiesAsync replaces every stored community: run these against a scratch database.
    private static async Task ReplaceRoundTripAsync(string provider)
    {
        await using var services = await LiveStore.ConnectAsync(provider, Ct);
        var store = services.GetRequiredService<IGraphStore>();
        try
        {
            await store.UpsertEntitiesAsync([.. Ids("test:m", 4).Select(id => new GraphEntity(id, id, "SERVICE", "", 1, ["eng-all"], []))], Ct);
            IReadOnlyList<GraphCommunity> hierarchy =
            [
                new("test0", 0, null, ["test:m00", "test:m01", "test:m02", "test:m03"]),
                new("test0.0", 1, "test0", ["test:m00", "test:m01"]),
            ];
            await store.ReplaceCommunitiesAsync(hierarchy, Ct);
            await store.ReplaceCommunitiesAsync(hierarchy, Ct);   // a replace, never a merge into the old ones

            var stored = await new Labs.LabStore(services).ReadCommunitiesAsync(Ct);
            Assert.Equal(["test0", "test0.0"], stored.Where(c => c.Id.StartsWith("test")).Select(c => c.Id));
            Assert.Equal("test0", stored.Single(c => c.Id == "test0.0").ParentId);
            await Assert.ThrowsAnyAsync<Exception>(() => store.ReplaceCommunitiesAsync([new("test1", 0, null, ["test:nope"])], Ct));
        }
        finally
        {
            await store.ReplaceCommunitiesAsync([], Ct);
            await LiveCleanup.RemoveTestEntitiesAsync(services, provider, Ct);
        }
    }

    [Fact]
    [Trait("Category", "RequiresNeo4j")]
    public Task Neo4j_ReplacesCommunities() => ReplaceRoundTripAsync("Neo4j");

    [Fact]
    [Trait("Category", "RequiresPostgres")]
    public Task PostgreSql_ReplacesCommunities() => ReplaceRoundTripAsync("PostgreSql");
}
