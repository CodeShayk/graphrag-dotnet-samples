# Chapter 16 — DRIFT Search

The lab answers Grace's vendor question (Q7) with DRIFT search: a primer reads the community reports nearest the
question in two folds, rounds of local search follow the questions those reports raise, and a reduce writes one
answer that cites documents. A trace counts every call by kind, depth, tokens and duration, so you can set each depth
against Table 16.2's envelope. The code lives in `src/Contoso.Atlas.Core/Search/Drift`:

| File | What it does | Listing |
|---|---|---|
| `prompts/drift-primer@v1.txt`, `DriftPrimer.cs` | `PrimerDraft`; `PrimeAsync`: the space guard, `VectorTarget.CommunityReports` search read with `await foreach`, `LoadInOrderAsync`, round-robin folds, two slots; `FoldAsync`: whole reports under F handles, fitted to the fold budget, Chapter 15's checks (a structural failure splits the fold once, then its reports count as unread) | 16.1, 16.2 |
| `DriftSearch.cs` | `FollowUp`; `FollowUpRoundsAsync`: follow-ups inherit their parent's score, `inputs.ForQuery(f.Text)` for each examined follow-up, repeats by normalized text or cosine ≥ `RepeatSimilarity`, `FollowUpsPerRound` per round, depth by depth, a soft deadline checked between rounds | 16.3 |
| `prompts/drift-local@v1.txt`, `DriftLocalStep.cs` | Chapter 14's pipeline with proportions 0.7 / 0.05, the drift-local prompt (original question, `<known>` best primer answer of at most 150 words, score, follow-ups) and the larger fixed part in `LocalBudget.For`; probe and one rebuild at ¾ | Example 16.1 |
| `prompts/drift-reduce@v1.txt`, `DriftReduce.cs` | Answers by score with their documents under D handles; lowest-scored answers cut first; unsupplied D handles stripped and counted; no probe rebuild, so the ceiling is 8d + 7 | Example 16.2 |
| `DriftModel.cs` | `DriftSearchOptions` (`Atlas:Search:Drift`), `IntermediateAnswer`, `DriftTrace` and Table 16.2's envelope | Table 16.1, 16.2 |

`Atlas:Search:Drift`: PrimerReports 10, PrimerFolds 2, Depth 1, FollowUpsPerRound 4, MaxDegreeOfParallelism 2,
RepeatSimilarity 0.95, **Deadline 00:10:00** (the companion default Table 16.1 refers to), TextUnitProp 0.7,
CommunityProp 0.05.

## Prerequisites

- The index from Chapter 13, report vectors included (Chapter 12's shortened report embeddings), on Neo4j or
  PostgreSQL, storage secrets in user-secrets on `src/Contoso.Atlas.Indexer`.
- Ollama with `atlas-qwen3-16k` and `nomic-embed-text`; set every `Atlas__Llm__<key>__Digest` and
  `Atlas__Embedding__Digest`.

## Run it

```bash
dotnet run --project chapters/Chapter16-DRIFT-Search -- ask --question q7 --depth 1
```

Listing 16.4's depth lab, three depths and three seeds:

```bash
for seed in 42 7 11; do
  for depth in 1 2 3; do
    Atlas__Indexing__CachePath=scratch/ch16-$seed-$depth \
    Atlas__Llm__answering__Seed=$seed \
      dotnet run --project chapters/Chapter16-DRIFT-Search -- ask --question q7 --depth $depth
  done
done
```

```powershell
foreach ($seed in 42, 7, 11) {
  foreach ($depth in 1, 2, 3) {
    $env:Atlas__Indexing__CachePath = "scratch/ch16-$seed-$depth"
    $env:Atlas__Llm__answering__Seed = "$seed"
    dotnet run --project chapters/Chapter16-DRIFT-Search -- ask --question q7 --depth $depth
  }
}
Remove-Item Env:Atlas__Indexing__CachePath, Env:Atlas__Llm__answering__Seed
```

`--depth` overrides `Atlas:Search:Drift:Depth`; `Atlas__Llm__answering__Seed` binds to the answering client's
`LlmClientSettings.Seed`. `Atlas:Indexing:CachePath` (resolved against the repository root; `scratch/` is
git-ignored) is the file cache of the extraction client only: answering calls never reach disk and use Chapter 4's
in-memory cache, which every `dotnet run` starts empty, so each run of the loop is cold either way. The lab prints
both facts, and says when the answering client runs at temperature 0, where the seed changes nothing.

Each run prints the primer answers, every follow-up with what happened to it (asked, repeat, not asked because the
round was full), the follow-up answers, whether the deadline cut rounds short, the answer and its documents, the calls
by kind against the nominal count and the ceiling, tokens, wall-clock time, and for q7 whether `DOC-ADR-0051` and
`DOC-PM-2025-021` are cited, whether the text names ADR-0051 and whether it states the absence as such (a phrase
check: read the answer yourself). It writes `captures/ask-q7-depth<N>-seed<S>.json` with the follow-ups each run
asked. DRIFT runs as an operator until Chapter 20: the primer reads reports whole. Nothing here was captured.

## Tests

`tests/Contoso.Atlas.Tests/Search/DriftSearchTests.cs` checks the three prompts against their parents line by line
(Examples 16.1 and 16.2), Table 16.2's envelope, a full question over the small index (two folds, stripped F
handles, repeats, depth-1 answers, D-handle citations and the trace), round-robin folds by rank, the per-round cap and
depth 2, the soft deadline, the space guard, repeat detection and the known-so-far cut, the local step's proportions
and smaller budget, the D-handle pattern and the lab's Q7 checks.
