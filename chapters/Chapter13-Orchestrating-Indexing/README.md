# Chapter 13 — Orchestrating Indexing: Resumable Runs and Incremental Updates

The lab hosts the index run host from `src/Contoso.Atlas.Indexer`: `IndexWorker` runs one index run at a time from an
in-process request channel, and the index API (`POST /api/index/runs`, `GET /api/index/runs/{runId}`,
`POST /api/index/runs/{runId}/cancel`) listens on `Chapter13:Url` (`http://localhost:5313`) while a run executes, so
you can read the run record from another terminal. It runs a full index over atlas-corpus v1.0, stops and resumes
it, replays it through the response cache, and applies atlas-corpus v1.1 as an incremental update.

| File | What it does | Listing |
|---|---|---|
| `src/Contoso.Atlas.Indexer/Pipeline/IIndexStage.cs` | The stage contract and `IStageOutputStore` | 13.1 |
| `.../Pipeline/FileStageOutputStore.cs` | One JSON file per key under `index/outputs/<stage>/`, written, flushed and renamed; a replay ignores existing outputs | — |
| `.../Pipeline/StageKeys.cs` | Table 13.1's keys; item keys start with the document or unit id | Table 13.1 |
| `.../Pipeline/ExtractStage.cs` | Bounded channel (64, `Wait`) feeding extraction at `MaxDegreeOfParallelism` | 13.2 |
| `src/Contoso.Atlas.Core/Llm/FileDistributedCache.cs`, `CacheScope.cs` | The file-backed response cache with hit/miss counts and the per-unit scope index | 13.3 |
| `src/Contoso.Atlas.Core/Llm/LlmServiceCollectionExtensions.cs` | Only the `extraction` client uses the file cache; the key gains `StructureAwareChunker.Version` | 13.4 |
| `.../Pipeline/IndexWorker.cs` | One run at a time, cancellation, a final status that is always written | 13.5 |
| `.../Pipeline/IndexRunRecord.cs` | `IndexRunRecord`, `RunVersions`, `StageProgress`, `RunAttempt`, `DocumentFingerprint`; `RunComparison` (field by field) | 13.6 |
| `.../Pipeline/IndexRunEndpoints.cs`, `IndexRunStore.cs` | `MapIndexRuns`; `TryQueueAsync` records and queues under one lock (`QueueResult(Request, MismatchedField)`), `Cancel`, `Track`/`Untrack`, `MarkAbandonedAsInterruptedAsync`, `FinishAttemptAsync` | 13.7 |
| `.../Pipeline/CorpusDiff.cs` | Diff by normalized content hash and ACL group (`AclChanged`) | 13.8 |
| `.../Pipeline/IncrementalUpdate.cs` | The five update steps, `OrphanCandidates`, `GraphChanges`, `ErasureCascade`, `RunChanges` | 13.9 |
| `IGraphStore.RemoveOrphansAsync`, `SweepOrphansAsync` | Neo4j and PostgreSQL orphan removal | 13.10, 13.11 |
| `.../Pipeline/ReportPlanner.cs` | Reuse a stored report only on membership, level and prompt version; a changed child regenerates its ancestors | 13.12 |
| `.../Pipeline/GraphStages.cs`, `ParseAndChunkStages.cs`, `IndexPipeline.cs` | The eight stages and the run | — |

## Prerequisites

- Ollama with `atlas-qwen3-8k` and `nomic-embed-text`. Chapter 4's options validation runs at startup for all three
  keyed clients, so set `Atlas__Llm__extraction__Digest`, `Atlas__Llm__answering__Digest` and
  `Atlas__Llm__judge__Digest` (all the qwen3:8b blob, Chapter 3) and `Atlas__Embedding__Digest` (Chapter 10).
- Neo4j 5.26 LTS with GDS, or PostgreSQL with pgvector (Chapter 9), credentials in user-secrets on
  `src/Contoso.Atlas.Indexer`. The run writes the whole graph, its communities and reports into the store.
- `Atlas:Indexing` in `appsettings.json`: `MaxDegreeOfParallelism` 2 (equal to `OLLAMA_NUM_PARALLEL`), `CachePath`
  `index/cache/`, `OutputsPath` `index/outputs/`, `RunsPath` `index/runs/`, all resolved against the repository root
  and git-ignored. They hold extraction replies from the restricted documents and WIKI-0457: protect them like the
  graph store. For the Section 13.3 checks, start with an empty `CachePath` (point it at a new folder with
  `Atlas__Indexing__CachePath`).

## Run it

The commands are the same in bash and PowerShell:

```bash
dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- index --corpus corpus/atlas-corpus-v1.0
# stop with Ctrl+C during the extract stage, then resume the same run
dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- index --resume atlas-index-r1
dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- index --replay atlas-index-r1
dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- update --corpus corpus/atlas-corpus-v1.1 --previous atlas-index-r1
# use the run id the update printed
dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- changes --run atlas-index-r2 --document DOC-WIKI-0311
```

- `index --corpus` prints a progress line as the run record changes, then the stage table: total, done, skipped,
  quarantined, cache hits, cache misses and token sums per stage. Total, done, skipped and quarantined describe the
  last attempt; hits, misses and tokens add up across attempts. Ctrl+C stops the host; the worker writes
  `Interrupted` before the process exits.
- `index --resume` is refused, naming the field, when a model digest, prompt version, chunker version or
  output-shaping setting differs from the record (`Atlas:Indexing:MaxDegreeOfParallelism` is recorded but ignored).
  It then prints check 1: misses from every attempt minus the entries in the cache folder should be at most the slot
  count.
- `index --replay` reruns parse through cluster ignoring their stage outputs and prints check 2: the misses this
  attempt added, expected 0. Reports are reused by membership, so the replay makes no report calls at all.
- `update` diffs the corpus against the previous run's manifest (on the sample: 6 added, 3 changed, WIKI-0311
  deleted, 48 unchanged), deletes what deleted and changed documents contributed, evicts WIKI-0311's stage outputs and
  scoped cache entries, chunks and extracts (unchanged documents are skipped by key), resolves, loads what changed,
  removes orphans, re-clusters, reuses reports by membership and re-embeds what changed. It writes a new run record.
- `changes` prints the diff, the added, re-summarized and removed entities, the per-level best-match Jaccard in both
  directions, and the reports reused, regenerated, retired and quarantined; `--document` checks that no document
  row, text unit, mention, relationship provenance, report source list, stage output or scope index still refers to
  the document.

Every captured record goes to `captures/<runId>.json`. Nothing in the chapter was measured: counts, times and diffs
come from your run records, on your corpus, model and GPU.

## Notes on the companion implementation

- The stages run in order: chunking finishes before extraction starts. Parsing and chunking make no model calls, so
  this costs little, and the extract stage's bounded channel still provides the back-pressure Section 13.2 describes.
- `ReportGenerator` gained an overload that regenerates only the planner's communities, seeds the reused reports as
  children a parent can substitute, scopes each community's calls with `CacheScope`, and reports each written level
  so a resumed run can reuse it.
- Retiring reports goes through `SweepOrphansAsync`: besides orphaned relationships and entities, it deletes any
  report that no stored community holds (and its vector with it).
- Each Ollama chat call's `Usage` is counted by a small `UsageCountingChatClient` inside the response cache.

## Tests

`tests/Contoso.Atlas.Tests/Indexing/IndexingTests.cs` covers the file cache (persistence, counts, scopes on writes and
reads, eviction, orphaned `.tmp` files), the extraction-only file cache registration, stage outputs and replay, the
stage keys, the extract stage (skips and a failing consumer that doesn't hang the producer), run comparison, the
queue (one waits, a third is refused, a refused start writes no record), resume refusal, the abandoned-run sweep, the
worker's Completed/Failed/Cancelled/Interrupted statuses, the corpus diff (synthetic and v1.0 against v1.1), orphan
candidates, graph changes, the orphan statements, the report planner and the erasure cascade.
