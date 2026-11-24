# Chapter 18 — Evaluating GraphRAG Against the Baseline

The harness answers the 40 questions in `eval/questions@v1.json` through the vector baseline, local search, global
search and routed search with three seeds, judges every answerable question against the baseline in both slot orders
with a judge from another model family, scores groundedness, and writes a report with question-level bootstrap
intervals.

| File | What it does | Listing |
|---|---|---|
| `src/Contoso.Atlas.Core/Evaluation/EvalQuestion.cs`, `eval/questions@v1.json` | The question record and the frozen set (Table 18.1's composition) | 18.1, Example 18.1 |
| `src/Contoso.Atlas.Core/Evaluation/AnswerPoints.cs` | Word-level answer points; the un-normalized leak and refusal checks | 18.2 |
| `src/Contoso.Atlas.Core/Evaluation/RetrievalMetrics.cs` | Recall@k, reciprocal rank, nDCG@k at document level; global search's evidence coverage | 18.3 |
| `prompts/judge-pairwise@v1.txt`, `Evaluation/PairwiseJudge.cs` | Two orders, one outcome (win, loss, tie, position flip, unparsed) | 18.4, 18.5 |
| `src/Contoso.Atlas.Core/Evaluation/GroundednessScorer.cs` | `GroundednessEvaluator` against the exact supplied context | 18.6 |
| `src/Contoso.Atlas.Core/Evaluation/Bootstrap.cs` | The percentile bootstrap that resamples questions with all their runs; Cohen's and weighted kappa | 18.7 |
| `src/Contoso.Atlas.Core/Evaluation/EvalRun.cs`, `EvalReport.cs` | Run records, the per-question edge check, scoring and the report (Example 18.2's shape) | Example 18.2 |
| `src/Contoso.Atlas.Core/Llm/AnswerSampling.cs` | The ask request's seed and temperature reach every answering call and global search's ShuffleSeed | Section 18.5 |
| `src/Contoso.Atlas.Core/Llm/ProbingChatClient.cs` | Chapter 3's truncation probe around every judge call; a truncated call is Unparsed or no score | Section 18.4 |
| `modelfiles/atlas-judge-16k.Modelfile` | The judge: `FROM gemma3:12b`, `num_ctx` 16384 | Section 18.4 |

Configurations for `--configs`: `vector`, `local`, `local-unfused` (local search with `Atlas:Search:Hybrid:Enabled`
false: Chapter 14's ranking, no keyword or vector leg, to isolate fusion), `global`, `routed`. The run record keeps the
answering client's cache hits and misses (`AnswerCacheHits`, `AnswerCacheMisses`).

Settings (`appsettings.json` here): `Atlas:Models:JudgeModel` is `atlas-judge-16k`; `Atlas:Evaluation:AnswerTemperature`
0.7 (the nonzero answering temperature each request sends, so seeds matter); `Atlas:Evaluation:Judge:Temperature` 0
(greedy: the spread comes from the answers alone; record your choice and keep it for Chapter 21);
`Atlas:Evaluation:Judge:Licence` (paste `ollama show --license gemma3:12b`; the run record keeps it);
`Atlas:Evaluation:KappaThreshold` unset (set it before the run if you want win rates withheld below it).

## Prerequisites

- Chapter 13's index (atlas-index-r1) on Neo4j or PostgreSQL; storage secrets in user-secrets on
  `src/Contoso.Atlas.Indexer`.
- Ollama with `atlas-qwen3-16k` and `nomic-embed-text` for `answer`; `gemma3:12b` pulled and `atlas-judge-16k` created
  (`ollama create atlas-judge-16k -f modelfiles/atlas-judge-16k.Modelfile`) for `judge`. Set
  `Atlas__Llm__judge__Digest` to the judge's weight digest, as for the other keys, and keep
  `ollama show --license gemma3:12b` with the run record.
- If `ollama ps` shows a CPU share for `atlas-judge-16k`, judge at `OLLAMA_NUM_PARALLEL=1` and note it in the run.

## Run it (Listing 18.8; the same commands work in bash and PowerShell)

```bash
dotnet run --project chapters/Chapter18-Evaluation -- answer --questions eval/questions@v1.json --configs "vector,local,global,routed" --seeds "42,7,11"
dotnet run --project chapters/Chapter18-Evaluation -- judge --run eval-r1
dotnet run --project chapters/Chapter18-Evaluation -- report --run eval-r1
```

`answer` starts the next run id (`eval-r1` the first time) unless you pass `--run eval-rN`; passing an existing run
resumes it. It fails loudly if an expected document has no text unit in the current index. Answers, judgments and
scores go to `eval/runs/<run>/` (git-ignored); the report goes to `captures/report-<run>.md`.

Budget the calls first (Table 18.2): 480 answer requests, 2,304 pairwise judgments and 384 groundedness scores for
four configurations, 32 judged questions and three seeds, plus one groundedness score per level-1 report. A global
answer is a full map-reduce. Answer first, unload the answering model (`keep_alive` 0; the command prints the curl
line), then judge, so the two models never share the GPU.

The runner calls the same ask pipeline the API hosts (`AskService`, in process): `vector`, `local` and `global` force
their mode as `POST /api/ask/{mode}` does and `routed` lets the router choose as `POST /api/ask` does, with the seed and
temperature in the ask request. Permission rows run as `eng-all`; global search, DRIFT and the vector baseline decline
them before Chapter 20, which tests that gate.

From Chapter 19 the harness is batch work: each model call waits for `Atlas:Serving:BatchWindow` (`19:00-07:00`)
and for 60 s without a query lease. Set `Atlas__Serving__BatchWindow=always` to run it now.

Nothing here was captured: your report carries your setup line, and a result on this sample corpus indicates
direction only.
