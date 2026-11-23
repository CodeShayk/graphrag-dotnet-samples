# Chapter 3 — Running Models Locally with Ollama

The lab measures what Atlas's runtime does: prefill and decode rates at a given slot count, which part of an
over-long prompt survives (the canary experiment), and which Chapter 2 baseline calls the model didn't read in
full (the truncation probe). The two derived models live in `modelfiles/`.

## Prerequisites

- .NET 10 SDK.
- **Ollama** with `qwen3:8b` pulled, for `throughput` and `canary`. Create the derived models from the repository root:

  ```bash
  ollama create atlas-qwen3-8k -f modelfiles/atlas-qwen3-8k.Modelfile
  ollama create atlas-qwen3-16k -f modelfiles/atlas-qwen3-16k.Modelfile
  ollama show atlas-qwen3-8k
  ollama ps
  ```

- Start the server with Atlas's settings (restart it whenever you change the slot count):

  ```bash
  export OLLAMA_NUM_PARALLEL=2
  export OLLAMA_NO_CLOUD=1
  ollama serve
  ```

  ```powershell
  $env:OLLAMA_NUM_PARALLEL = "2"
  $env:OLLAMA_NO_CLOUD = "1"
  ollama serve
  ```

- `probe` needs no services, only Chapter 2's `captures/baseline-k20.jsonl`. No Neo4j or PostgreSQL anywhere.

## Run it

From the repository root:

```bash
dotnet run --project chapters/Chapter03-Running-Models-Locally -- throughput --slots 1 --model atlas-qwen3-8k --num-ctx 8192
# restart Ollama with OLLAMA_NUM_PARALLEL=2, then:
dotnet run --project chapters/Chapter03-Running-Models-Locally -- throughput --slots 2 --model atlas-qwen3-8k --num-ctx 8192
dotnet run --project chapters/Chapter03-Running-Models-Locally -- canary --model qwen3:8b --num-ctx 4096
dotnet run --project chapters/Chapter03-Running-Models-Locally -- canary --model atlas-qwen3-16k --num-ctx 16384
dotnet run --project chapters/Chapter03-Running-Models-Locally -- probe
```

- `throughput` sends one warm-up call (discarded), then 40 "summarize this excerpt" prompts built from baseline
  chunks straight to `/api/chat` (`num_predict` 256, thinking off), at most `--slots` at a time. It prints per-call
  prefill and decode rates and aggregate throughput, and saves them with a setup line to
  `captures/throughput-<model>-ctx<n>-slots<n>.txt`. Keep `ollama ps` open and note the PROCESSOR column.
- `canary` builds a ~12,000-token prompt (tiktoken estimate) from baseline chunks, plants three random
  `CANARY-` strings near the start, middle and end, and prints what the model says it can see. Saved to
  `captures/canary-<model>-ctx<n>.txt`.
- `probe` replays `chapters/Chapter02-Vector-RAG-Baseline/captures/baseline-k20.jsonl` through `TruncationProbe`,
  taking the loaded context from the log's header, and prints a verdict per row.

Then rerun the baseline on the answering model (Listing 3.6); `BaselineRag` now sends `num_ctx` 16384:

```bash
export Atlas__Models__Chat=atlas-qwen3-16k
dotnet run --project chapters/Chapter02-Vector-RAG-Baseline -- baseline --k 20
```

## Settings

`appsettings.json` holds `Atlas:TruncationProbe` (`MinRatio` null until you calibrate it with
`TruncationProbe.Calibrate`, `CeilingSlackTokens` 64). With `MinRatio` unset the probe runs only the ceiling test.
