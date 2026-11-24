# Chapter 20 — Security, Privacy and Governance

The lab asks Samir's and Priya's Q5 and Tomás's Q6 against the hardened index, runs the canary scan over every
derived artifact, and runs the review gate that decides whether a new run may serve.

| File | What it does | Listing |
|---|---|---|
| `src/Contoso.Atlas.Core/Chunking/StructureAwareChunker.cs`, `Parsing/DocumentBuilder.cs` | Hidden blocks leave the chunker's input (`Atlas:Chunking:StripHiddenBlocks`, default true) and the content hash (`norm-v2`); the parse report keeps `html.hidden-text` | Section 20.2 |
| `src/Contoso.Atlas.Indexer/Pipeline/QuarantineStep.cs` | `QuarantineEntry`, `QuarantineList` (`index/quarantine-list.jsonl`, ids only), `CacheErasure.EvictUnitsAsync`, `IndexStages.ClusterAndReportAsync` and the step itself; the pipeline quarantines every unit flagged `unit:instruction-like` and the chunk stage of later runs drops listed units | 20.1 |
| `src/Contoso.Atlas.Core/Storage/*/…Quarantine.cs` | `IGraphStore.DeleteTextUnitsAsync`: units, vectors and MENTIONS go, RELATED provenance is stripped, the document stays | Section 20.2 |
| `src/Contoso.Atlas.Core/Security/DerivedVisibility.cs`, `DerivedVisibilityFilter.cs` | Dependency-based visibility with scoped variants (`GraphEntity.ScopedDescription`, `GraphRelationship.ScopedDescription`), applied by local, global and DRIFT search | 20.2 |
| `src/Contoso.Atlas.Core/Resolution/GraphBuilder.cs`, `PersonPolicy.cs` | Scoped descriptions for mixed entities and relationships; relationship `AclGroups` stored in both backends; PERSON keeps only dated roles, with no profile | 20.5 |
| `src/Contoso.Atlas.Core/Reports/ScopedReportVariants.cs`, `ReportGenerator.cs` | Each mixed community gets a second report built from what eng-all may see (scoped descriptions, eng-all relationships, children's scoped variants), stored as `CommunityReport.ScopedVariant` with `AclGroups` eng-all; eng-all callers read it in place of the full report | Section 20.3 |
| `src/Contoso.Atlas.Core/Embeddings/IVectorIndex.cs` (`VectorTarget.ScopedEntities`) | The scoped description's own vector index (`entity_scoped_embedding` on Neo4j, `entities.scoped_embedding` on PostgreSQL); eng-all callers seed through it | Section 20.3 |
| `GraphRelationship.ScopedWeight` | A mixed relationship's weight recomputed from eng-all mentions, without a model call; the scoped row ranks by it | Section 20.3 |
| `src/Contoso.Atlas.Indexer/Pipeline/IncrementalUpdate.cs` (`ErasureCascade`) | Erasure also evicts the summary replies of every entity and relationship the erased units supported (summarization runs under `CacheScope.Summary(<entity id or source|target|kind>)`, a `summary-<16 hex>` scope) and the report replies of every community above them (community-id scopes); an update evicts a changed document's superseded units the same way (`EvictSupersededAsync`); `ResidualCacheEntries` counts what any of those scopes still holds | Section 20.4 |
| `src/Contoso.Atlas.Indexer/Pipeline/ErasureLog.cs` | `index/erasure-log.jsonl`: the erasure cascade appends each deleted `DOC-` id and its unit ids; the run's erasure records count leftover cache scope entries; `ReplayAsync` re-deletes after a restore; the gate's run-record check runs Listings 20.3/20.4 for every logged document | Section 20.4 |
| `src/Contoso.Atlas.Core/Security/ErasureCheck.cs` | Residual references after an erasure, Neo4j and PostgreSQL, and the erasure log record | 20.3, 20.4 |
| `src/Contoso.Atlas.Core/Security/CanaryScan.cs`, `ReviewGate.cs` | The canaries, and the gate's four checks | 20.6 |
| `src/Contoso.Atlas.Indexer/Pipeline/PublishStep.cs` | Each run's own store (`RunStoreTargets`) and publishing (`index/runs/published.json`); the API clears its answer cache when the published run changes | Section 20.5 |

From this chapter, `eng-all` callers may use local, global and DRIFT search (`atlas-reader` policy); the vector
baseline stays an operator comparison. When the visible context can't support an answer and the scope filter removed
candidates, the answer is the permission decline ("the answer isn't in documents your access covers"), which names no
withheld document.

## Prerequisites

- An index run built with this chapter's changes: atlas-index-r3, which re-chunks WIKI-0457 without its hidden block,
  quarantines instruction-like units, re-resolves under the PERSON policy and stores relationship access groups and
  scoped variants. Indexes from earlier chapters have no relationship groups, so `eng-all` callers see no
  relationships there (visibility fails closed).
- Each run builds in its own store. On PostgreSQL, run atlas-index-r3 against the database `atlas_r3` (an update
  copies the previous run's first: `CREATE DATABASE atlas_r4 TEMPLATE atlas_r3;`) by pointing
  `Atlas__Storage__PostgreSql__ConnectionString` at it. On Neo4j 5.26 Community, which allows one user database, start a
  second container and name its Bolt URI in `Atlas:Storage:Neo4j:RunUris:atlas-index-r3`. The gate reads that store.
- Ollama with `atlas-qwen3-16k` and `nomic-embed-text` (digests set) for `ask` and the gate's question rows.

## Run it (Listing 20.7; identical in PowerShell)

```bash
dotnet run --project chapters/Chapter20-Security-and-Governance -- gate --run atlas-index-r3 --previous atlas-index-r1
dotnet run --project chapters/Chapter20-Security-and-Governance -- ask --question q5 --as samir
dotnet run --project chapters/Chapter20-Security-and-Governance -- ask --question q5 --as priya
dotnet run --project chapters/Chapter20-Security-and-Governance -- scan --all-levels --include-variants
dotnet run --project chapters/Chapter20-Security-and-Governance -- ask --question q6 --as tomas --show-artifacts
```

`replay-erasures` replays `index/erasure-log.jsonl` after a restore and counts what still points at each logged
document. `Atlas:Chunking:StripHiddenBlocks` is recorded in the run settings and keys the chunk outputs, so a run
recorded with the other value can't be resumed and toggling it re-chunks.
`scan --include-files` also scans the response cache and stage outputs (a hit means an old reply survived eviction).
The gate writes its result to `index/outputs/gate/` and, when every check passes, publishes the run; otherwise the
previous run keeps serving. Mark a quarantine list reviewed by setting `QuarantineReviewed` in the run record after you
have read it, and set `Chapter20__DigestChangeIntended=true` when a digest change is deliberate.

Test users: `samir` (eng-all), `priya`, `tomas` and `leah` (both groups). Nothing here was captured: record your
results with the setup line on atlas-index-r3, gated against atlas-index-r1.
