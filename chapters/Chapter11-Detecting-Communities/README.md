# Chapter 11 — Detecting Communities with Leiden

The lab partitions the resolved graph into a root-first hierarchy of connected communities, with Leiden in Neo4j
Graph Data Science or in-process in C# for PostgreSQL, writes it through `IGraphStore.ReplaceCommunitiesAsync`,
compares runs by membership and lists each community's top members. The code lives in
`src/Contoso.Atlas.Core/Communities`:

| File | What it does | Listing |
|---|---|---|
| `ICommunityDetector.cs` | `HubPolicy`, `LeidenSettings`, `CommunityAssignment`, `GraphCommunity`, `ICommunityDetector` | 11.7 |
| `ClusteringOptions.cs` | `Atlas:Clustering` (Resolution 1.0, Seed 42, MaxClusterSize 10, Theta 0.01, ExcludedEntityIds, DownWeightedEntityIds, DownWeightFactor 0.25); `ToSettings` maps the three hub keys onto `LeidenSettings.Hubs` | — |
| `Neo4j/GdsCommunityDetector.cs` | Undirected, summed Cypher-aggregation projection with hubs and scope, `gds.leiden.stream` at concurrency 1, drop in `finally`; `gds.version()`; drops leftover `atlas-entities-*` projections | 11.1, 11.2 |
| `InProcess/load-graph.sql`, `InProcess/WeightedGraph.cs` | The undirected summed graph from PostgreSQL; ordinal-sorted ids and compact sorted adjacency | 11.3 |
| `InProcess/LeidenAlgorithm.cs` | `Run`, `MoveNodesFast`, `Shuffled` (seeded Fisher–Yates), `Refine`, `Aggregate`, `LiftPartition`, `ComposeInPlace`, `Renumber` | 11.4, 11.5 |
| `InProcess/InProcessCommunityDetector.cs` | Loads the graph once per build (scope null), applies down-weighting in C#, cuts scoped subgraphs in memory | — |
| `HierarchyBuilder.cs` | Recursive re-partitioning over the size cap, ids `c3`, `c3.1`, …, oversized leaves and the depth limit logged | 11.8 |
| `MembershipDiff.cs` | Weighted best-match Jaccard, and level-by-level agreement in both directions | 11.6 |

`IGraphStore` gains `ReplaceCommunitiesAsync` (Neo4j: one managed transaction that deletes every `Community`,
then Listing 11.9's membership and `PARENT_OF` writes with a membership count check, and a `community_id`
constraint; PostgreSQL: Listing 11.10's `communities` and `community_members` tables in `schema.sql`, replaced in
one transaction, level by level). `AddAtlasGraphStore` registers the detector that matches
`Atlas:Storage:Provider`, `ClusteringOptions` and `HierarchyBuilder`.

## Prerequisites

- Chapter 9's `load` on the backend you choose (and Chapter 10's vectors are not needed here). No model calls.
- Neo4j: the container from Listing 9.3 with `NEO4J_PLUGINS='["graph-data-science"]'`. PostgreSQL: nothing extra.

## Run it

The commands are the same in bash and PowerShell:

```bash
dotnet run --project chapters/Chapter11-Detecting-Communities -- cluster --seed 42 --out captures/run-a.json
dotnet run --project chapters/Chapter11-Detecting-Communities -- cluster --seed 42 --out captures/run-b.json
dotnet run --project chapters/Chapter11-Detecting-Communities -- cluster --seed 7 --out captures/run-c.json
dotnet run --project chapters/Chapter11-Detecting-Communities -- diff captures/run-a.json captures/run-b.json
dotnet run --project chapters/Chapter11-Detecting-Communities -- diff captures/run-a.json captures/run-c.json
dotnet run --project chapters/Chapter11-Detecting-Communities -- inspect --level 0 --top 5
```

Switch backends with `export Atlas__Storage__Provider=PostgreSql` (bash) or
`$env:Atlas__Storage__Provider = "PostgreSql"` (PowerShell).

- `cluster --seed N --out <file>` drops leftover `atlas-entities-*` projections (Neo4j), records `gds.version()`
  (or the .NET version for the in-process detector), builds the hierarchy, replaces the stored communities and
  prints the setup line (backend, engine and concurrency, projected node and edge counts, γ, θ, seed, cap, hubs),
  the number of levels and the community sizes per level. A path starting `captures/` is written to this lab's
  `captures/` folder. Every `cluster` replaces the stored hierarchy, so run `cluster --seed 42` last before
  `inspect` and Chapter 12.
- `diff <a> <b>` prints the weighted best-match Jaccard per level in both directions. It reads only the two files.
- `inspect --level L --top N` lists the stored communities at level L with their size and top N members by
  Chapter 8's degree (distinct neighbours; ties by id), in Example 11.1's shape.

The number of levels, community sizes and agreement between seeds or backends come from your run only. A level 1
exists only when a root community holds more than ten entities.

## Tests

`tests/Contoso.Atlas.Tests/Communities/CommunityTests.cs` reproduces Table 11.1's modularity values, and checks the
in-process Leiden for same-seed determinism (also under reordered input), connected communities on several seeds,
recovery of planted cliques, the effect of γ, hub exclusion and down-weighting, and aggregation that preserves
weighted degree. The hierarchy tests cover the size-cap split, ids and levels, child-subset invariants, a clique
that won't split (logged) and the depth limit (logged). Two live tests of `ReplaceCommunitiesAsync` carry
`Category=RequiresNeo4j` / `RequiresPostgres`; they replace every stored community, so point them at a scratch
database.
