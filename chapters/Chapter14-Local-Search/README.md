# Chapter 14 — Local Search

The lab answers a question with local search: seed entities from the question (vector search plus every entity an
alias in the question can mean), two capped hops through `IGraphStore` with the owners and leads of every reached
service pinned, three ranked pools fitted to a budget computed from the 16,384-token loaded context of
`atlas-qwen3-16k`, and an answer whose `[R#]` and `[S#]` handles resolve to documents, sections and pages. It prints
the answer beside the Chapter 2 baseline when asked. The code lives in `src/Contoso.Atlas.Core/Search/Local`:

| File | What it does | Listing |
|---|---|---|
| `SeedFinder.cs` | `SeedEntity`, `SeedResult`; the space guard, the `search_query: ` embedding, one search at `SimilarityPool` (100), alias candidates on top of the top-10, the `local.seeds` log line | 14.1 |
| `NeighbourhoodRanker.cs` | `FetchedEdge`, `RankedEdge`; `CapPerEntity`: pinned `OWNS`/`LEADS` from the service side, in-network first, then similarity × log(1 + weight) | 14.4 |
| `NeighbourhoodExpander.cs` | Two hops, the next frontier by edge score, then a pinned-only call for services no hop expanded | 14.5 |
| `LocalBudget.cs` | `LocalSearchOptions` (bound from `Atlas:Search:Local`) and `LocalBudget.For`: X = min(MaxTokens, ⌊(C − O) ÷ r⌋ − P) | 14.6 |
| `prompts/local-answer@v1.txt`, `LocalAnswerer.cs` | The answer prompt (`{{asOf}}` = `Atlas:Search:AsOf`, 2026-03-02); probe check, handle resolution, `[unsupported]`, refusal | 14.7, 14.8 |
| `LocalContext.cs` | `LocalRanking` (units by support, seed rank, own similarity; reports from each seed's leaf community) and `LocalContextBuilder` (pinned rows, entity rows, ranked relationships; reports; whole units with the leftovers) | — |
| `LocalSearch.cs` | The pipeline, access rules, one rebuild at ¾ budget, `AddAtlasLocalSearch` (the proportion check runs at startup) | — |

`IGraphStore` gains the capped hop `GetNeighbourhoodAsync(frontier, pinnedKinds, fetchPerEntity, pinnedOnly, ct)`
(Listings 14.2 and 14.3), `GetTextUnitsAsync`, `GetMentionsAsync` and `GetCommunityReportsAsync`.
`AliasTable.CandidatesIn` (Chapter 8's normalizer, whole token runs, all-capital aliases matched in capitals only),
and `IVectorIndex.SearchAsync(target, ReadOnlyMemory<float>, k, ct)`, a stream in the current embedding space, are
new too.

## Prerequisites

- The index from Chapter 13 (or Chapters 9 to 12): entities, relationships, text units with vectors, communities and
  reports, on the backend in `Atlas:Storage:Provider`, with the storage secrets in user-secrets on
  `src/Contoso.Atlas.Indexer`.
- Ollama with `atlas-qwen3-16k` and `nomic-embed-text`; set `Atlas__Llm__extraction__Digest`,
  `Atlas__Llm__answering__Digest`, `Atlas__Llm__judge__Digest` and `Atlas__Embedding__Digest`.
- `--compare-baseline` reads `chapters/Chapter02-Vector-RAG-Baseline/captures/baseline-k20.jsonl`.
- `Atlas:Search:TokenizerRatio` is 1.3, the pessimistic value Section 14.3 works with: put your Chapter 6 ratio there.

## Run it

The commands are the same in bash and PowerShell:

```bash
dotnet run --project chapters/Chapter14-Local-Search -- ask --question q1 --compare-baseline
dotnet run --project chapters/Chapter14-Local-Search -- ask --question q1 --top-k-entities 5 --hub-cap 3
dotnet run --project chapters/Chapter14-Local-Search -- ask --question q1 --top-k-entities 20 --hub-cap 25
dotnet run --project chapters/Chapter14-Local-Search -- ask --question q3
dotnet run --project chapters/Chapter14-Local-Search -- ask --question q4
dotnet run --project chapters/Chapter14-Local-Search -- ask --question "Which carrier did Contoso sign after 2026-03-02?"
```

`ask` prints the setup line, the seeds and how each arrived, the budget and the tokens each pool used (and what
passed to text units), the row counts, for q1 the four dependency edges and owner rows that reached the context and
the similarity-pool ranks of BillingService and CarrierPortal (Table 14.3), the answer, its sources, any
`[unsupported]` handles, and the estimated prompt tokens beside `InputTokenCount`. A refusal names the seeds, the rows
in each pool and their documents. Each run writes `captures/ask-<id>-k<k>-cap<cap>.json`.

The lab runs as an operator holding both access groups. For an `eng-all`-only caller, `LocalSearch` drops restricted
text units and serves no reports (Chapter 12's interim rule); entity and relationship descriptions stay unfiltered
until Chapter 20. Nothing here was captured: answers, ranks and token counts come from your run.

## Tests

`tests/Contoso.Atlas.Tests/Search/LocalSearchTests.cs` (with the in-memory store and vector index in
`Fakes/InMemoryGraphStore.cs` and the small index in `Search/SearchWorld.cs`) covers alias candidates, the seed
finder (prefix, alias seeds on top, the space guard), the ranker (pinned rows past the cap, in-network first,
similarity over weight, and the hub trap without similarity), two hops with the pinned-only call, both hop
statements, Table 14.1's budget, the startup check, the context's fill order, leftovers and tag neutralization,
the pool rankings, the prompt, citation resolution, `[unsupported]`, refusals, the rebuild, access rules and the
lab's Q1 checks.
