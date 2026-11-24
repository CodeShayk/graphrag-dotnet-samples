# Chapter 19 — Serving Atlas in Production

The service now runs under Aspire: `src/Contoso.Atlas.AppHost` starts Ollama (data volume, GPU), the graph store chosen
by `Atlas:Storage:Provider`, the API and the Indexer. The API streams answers as server-sent events, one sentence at a
time after the citation gate; the Indexer yields the GPU to questions. This lab is a streaming client for the ask
endpoints, and the cancellation lab.

| File | What it does | Listing |
|---|---|---|
| `src/Contoso.Atlas.Core/Llm/SlotGateChatClient.cs` | A slot gate per model (`Atlas:Serving:SlotsPerModel`, 2), just inside the cache and outside OpenTelemetry; waits land as `atlas.slot.wait` events | 19.1 |
| `src/Contoso.Atlas.Indexer/Pipeline/GpuSchedule.cs` | `WaitForGpuAsync` before each extraction, report and embed call (and each of Chapter 18's harness calls): batch window `19:00-07:00`, query leases, 60 s quiet period; `QueryLeases` on the API side | 19.2 |
| `src/Contoso.Atlas.Api/AskEndpoints.cs` | `POST /api/ask` and `POST /api/ask/{mode}` as `TypedResults.ServerSentEvents`, the `atlas-operator` policy (both groups), the `ask` concurrency limiter (4 permits, queue 8, then 429) | 19.3 |
| `src/Contoso.Atlas.Api/AskStream.cs` | Route, cache, prepare, stream, gate each sentence (`SentenceBuffer`, `StreamingGate`), `done` with the citation map and `indexInFlight` | 19.4, Example 19.1 |
| `src/Contoso.Atlas.AppHost/Program.cs` | Ollama with `WithDataVolume`/`WithGPUSupport`/`AddModel`; `neo4j:5.26-community` with the `neo4j-password` parameter, or `pgvector/pgvector:pg17` | 19.5 |
| `src/Contoso.Atlas.ServiceDefaults/Extensions.cs` | Traces from `Atlas.Llm`, `Atlas.Search`, `Atlas.Indexing`; the standard resilience handler removed | 19.6 |
| `src/Contoso.Atlas.Core/Search/AtlasTelemetry.cs` | Retrieval spans (`local.seeds`, `local.expand`, `local.budget`, `global.plan`, `global.map`); content capture off in code | 19.7 |
| `src/Contoso.Atlas.Api/AnswerCache.cs` | `AnswerCacheKey.For` (question, scope, mode, index run, model digest, prompt version) and the in-memory, 24-hour, size-bounded cache | 19.8, Table 19.2 |
| `src/Contoso.Atlas.Api/TestUsers.cs` | The development authentication scheme: header `X-Atlas-User` with `samir` (eng-all), `priya`, `tomas`, `leah` (both groups) | Section 19.2 |

The index-run endpoints moved from the Indexer to the API (`POST /api/index/runs`, `GET /api/index/runs/{runId}`,
`POST /api/index/runs/{runId}/cancel`). The API writes a Queued run record; the Indexer's worker polls the run store
every `Atlas:Serving:PollInterval`, polls a running record's cancellation flag at the same interval and cancels the
run's token when the flag is set. Both hosts
resolve `index/`, `prompts/` and `corpus/` against the repository root, so they share one run store.

`Atlas:Serving`: BatchWindow `19:00-07:00` (or `always`), QuietPeriod 60 s, PollInterval 5 s, SlotsPerModel 2 (must
match the server's `OLLAMA_NUM_PARALLEL`). Outside the window, index runs and Chapter 18's harness hold at their next
model call; set `Atlas__Serving__BatchWindow=always` to run them now.

## Prerequisites

- Docker with GPU passthrough (NVIDIA Container Toolkit on Linux, Docker Desktop with WSL2 GPU support on Windows),
  the .NET 10 SDK and the Aspire 13.6.5 AppHost SDK (restored by `dotnet run`).
- The Neo4j password as an AppHost parameter:
  `dotnet user-secrets set "Parameters:neo4j-password" "<password>" --project src/Contoso.Atlas.AppHost`. For
  PostgreSQL, set `Atlas:Storage:Provider` to `PostgreSql` in the AppHost's user-secrets, and
  `Parameters:atlas-query-connection-string` for Chapter 17's read-only role.
- Once the Ollama container is up, create Chapter 3's derived models inside its volume with `OLLAMA_HOST` set to the
  endpoint the dashboard shows: `ollama create atlas-qwen3-8k -f modelfiles/atlas-qwen3-8k.Modelfile` and the same for
  `atlas-qwen3-16k`. Set the digests (`Atlas__Llm__<key>__Digest`, `Atlas__Embedding__Digest`) for the API and the Indexer.
- The index from Chapter 13 in the store the AppHost starts (a fresh container volume starts empty: queue a run with
  `POST /api/index/runs` and `{"corpus": "corpus/atlas-corpus-v1.0"}` as an operator).

## Run it (Listing 19.9; bash, two terminals)

```bash
export Atlas__Indexing__CachePath=./scratch/ch19-llm-cache
dotnet run --project src/Contoso.Atlas.AppHost
# second terminal:
dotnet run --project chapters/Chapter19-Serving-Atlas -- stream --question q1 --cancel-after 5s
dotnet run --project chapters/Chapter19-Serving-Atlas -- stream --question q2 --mode global --cancel-after 5s --ignore-cancellation
dotnet run --project chapters/Chapter19-Serving-Atlas -- stream --question q1
# restart the AppHost (answering calls use the in-memory cache, so the restart alone clears them), then:
dotnet run --project chapters/Chapter19-Serving-Atlas -- stream --question q2 --mode global
```

In PowerShell the first line is `$env:Atlas__Indexing__CachePath = "./scratch/ch19-llm-cache"`.

The client posts to `Chapter19:ApiUrl` (default `http://localhost:5280`, the API's launch profile; override with
`Chapter19__ApiUrl`) as `Chapter19:User` (default `tomas`, an operator). It prints every event with its time since the
request and the time to the first sentence. `--cancel-after` aborts the request; `--ignore-cancellation` sends
`X-Atlas-Ignore-Cancellation`, which a Development API honours by running global search's map calls with
`CancellationToken.None` (Figure 19.2's red path).

After the five-second cancel, check the answering span (cancelled, no output-token count), GPU utilization
(`nvidia-smi`) and the Ollama console log in the dashboard. Don't use `ollama ps` as evidence. A completed Q1 lands in
the answer cache, so cancel it before you let it complete. Nothing here was captured: record your traces with the
setup line.
