# Chapter 15 — Global Search

The lab answers Grace's question about recurring root causes (Q2) by map-reducing community reports. It prices a
question before spending a call (`plan --levels`), runs the static cover of a level or dynamic selection from the
root, prints a footer that counts every drop between map and reduce, and takes the numbers from a classified field on
each postmortem instead of from the answer. The code lives in `src/Contoso.Atlas.Core/Search/Global`:

| File | What it does | Listing |
|---|---|---|
| `MapPlanner.cs` | `GlobalSearchOptions` (`Atlas:Search:Global`: Level 1, DataMaxTokens 12000, MapReserveTokens 1500, ShuffleSeed 42, MaxDegreeOfParallelism 2, ReduceReserveTokens 1000, Dynamic: Threshold 1, MaxLevel 2), `MapPlanner.BatchBudget` and `Plan` (ordinal sort, seeded shuffle, whole-report packing, lower bound), `MapPlan`, `MapBatch`, `RenderedReport` | 15.1 |
| `prompts/global-map@v1.txt`, `GlobalPrompts.cs` | The map prompt; reports rendered as title, summary and findings under batch-local F handles (no impact); data tags neutralized | 15.2 |
| `MapStep.cs` | `MapPointDraft`, `MapDraft`, `RunBatchAsync`: structural failures fail the batch; zero, out-of-range and unsupported points drop; unsupplied handles are counted; `MapBatchResult.Ok/Failed`, `MapDrops`, `MapPoint`, `FindingRef` | 15.3 |
| `prompts/global-reduce@v1.txt`, `ReduceStep.cs` | Sort by score, then batch and position; fill the reduce budget lowest-score-last; `Handle()` reads `[P1][P4]` and `[P1, P4]`; `StripUnsupplied` uses the same pattern; points to findings to text units to `DOC-` ids; one rebuild at ¾ on a suspect probe; `GlobalAnswer.NotFound` | 15.4, 15.5 |
| `prompts/global-rate@v1.txt`, `DynamicSelector.cs` | `SelectAsync` from the root down, `RateAsync` (an unparseable reply returns the threshold, so it fails open); every pruned community is logged as `global.pruned` | 15.6, 15.7 |
| `CommunityTree.cs` | `StoredReport`, `AtLevel`, `ChildrenOf`, and the level cover (the level plus coarser leaves) | — |
| `GlobalSearch.cs` | The run: cover or dynamic selection, the plan, map calls at `MaxDegreeOfParallelism`, one split on a structural failure, results sorted by batch, the reduce, `GlobalFooter` | — |
| `PostmortemCounts.cs` | `RootCauseCounts` over `Document.Metadata["rootCause"]` by year and access scope (Listing 15.8); `RootCauseClassifier` with `prompts/root-cause@v1.txt` on the extraction client | 15.8 |

`IGraphStore.GetCommunityReportsAsync` (added for Chapter 14's report pool) supplies the reports and the tree.
`tests/Contoso.Atlas.Tests/Labels/root-causes.json` labels every postmortem in the sample with its intended category.

## Prerequisites

- The index from Chapter 13: communities and reports in the store (Neo4j or PostgreSQL, secrets in user-secrets on
  `src/Contoso.Atlas.Indexer`). `plan --levels` needs only the store.
- `ask`: Ollama with `atlas-qwen3-16k`; `classify`: `atlas-qwen3-8k`. Set `Atlas__Llm__<key>__Digest` for
  extraction, answering and judge. `counts` reads `captures/root-causes.json` and the corpus only.
- `Atlas:Search:TokenizerRatio` (1.3) is r in the batch budget: put your Chapter 6 value there.

## Run it

```bash
dotnet run --project chapters/Chapter15-Global-Search -- plan --levels
dotnet run --project chapters/Chapter15-Global-Search -- ask --question q2 --level 0
dotnet run --project chapters/Chapter15-Global-Search -- ask --question q2 --level 1
dotnet run --project chapters/Chapter15-Global-Search -- ask --question q2 --level 0 --dynamic
dotnet run --project chapters/Chapter15-Global-Search -- ask --question q2 --level 1 --dynamic
dotnet run --project chapters/Chapter15-Global-Search -- classify --type postmortem
dotnet run --project chapters/Chapter15-Global-Search -- counts --year 2025 --scope eng-all
# timed runs: add --no-cache so every call reaches Ollama
dotnet run --project chapters/Chapter15-Global-Search -- ask --question q2 --level 1 --no-cache
# seed 7 shown; repeat the ask runs with 13
export Atlas__Search__Global__ShuffleSeed=7
# for one slot: restart Ollama with OLLAMA_NUM_PARALLEL=1 as in Listing 3.6, then
export Atlas__Search__Global__MaxDegreeOfParallelism=1
```

```powershell
$env:Atlas__Search__Global__ShuffleSeed = "7"
$env:Atlas__Search__Global__MaxDegreeOfParallelism = "1"
```

- `plan --levels` prints, per level, the cover's reports, their tiktoken total, the batch budget and the map calls
  (lower bound / packed), and marks the configured level. Planned total = packed + 1 reduce.
- `ask` prints the plan, the answer, its sources, a warning when every cited postmortem predates 2025, and the footer
  (planned and actual calls, rating calls, split batches, unread reports, dropped points by reason, points cut at
  the reduce, flagged reports read, seed), then writes `captures/ask-q2-level<N>[-dynamic]-seed<S>.json` with every
  batch's points. With `--dynamic`, `--level` sets `Atlas:Search:Global:Dynamic:MaxLevel`. `--no-cache` swaps the
  `answering` key for Chapter 6's uncached client; without it, a rerun in the same process would replay from
  Chapter 4's in-memory cache, and each `dotnet run` starts cold anyway.
- `classify --type postmortem` classifies every postmortem (categories fixed: certificates-and-credentials,
  retry-storms, configuration-drift, other); a reply whose category isn't listed or whose quote isn't in the root
  cause section stays `unclassified`. It prints agreement with the labels file and writes `captures/root-causes.json`.
- `counts --year 2025 --scope eng-all` counts that classification for the postmortems the scope can read; use
  `--scope eng-all,fin-eng-restricted` for an operator. On the labels, the counts are 7 / 6 / 5 / 4 of 22 for an
  operator and 6 / 5 / 5 / 3 of 19 for `eng-all`; yours depend on the classifier.

Run global search only as an operator holding both scopes until Chapter 20: level-1 reports can draw on the
restricted postmortems. Nothing in the chapter was captured; times, calls and themes come from your runs.

## Tests

`tests/Contoso.Atlas.Tests/Search/GlobalSearchTests.cs` covers Table 15.1's budget, the seeded plan and its lower
bound, the four prompt files, map rendering, Example 15.2's two replies, `Handle()` in both shapes, `StripUnsupplied`,
the reduce's sort, cut and citation chain, the level cover, dynamic selection (pruning, failing open, MaxLevel), the
split on a structural failure with the footer, the counts from the labels (7/6/5/4 and 6/5/5/3) with the
`unclassified` bucket, the classifier's checks and the lab's level plan.
