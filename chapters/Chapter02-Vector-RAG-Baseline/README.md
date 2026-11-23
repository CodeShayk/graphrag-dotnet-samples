# Chapter 2 — A Vector-RAG Baseline for Atlas

The lab builds the plainest RAG system that can answer Contoso's questions: a plain-text extractor, a fixed-size
chunker (600 tokens, 100 overlap), `nomic-embed-text` embeddings in an in-memory VectorData collection, and
`qwen3:8b` answering from `prompts/baseline-answer@v1.txt` with chunk-id citations. It runs the seven signature
questions at each `--k` and writes a baseline log per k, then summarizes the logs to flag entries the model may
not have read in full.

## Prerequisites

- .NET 10 SDK.
- **Ollama** on `http://localhost:11434` with both models pulled:

  ```bash
  ollama pull qwen3:8b
  ollama pull nomic-embed-text
  ```

  The lab fails fast with a message if Ollama isn't reachable or a model is missing. No Neo4j or PostgreSQL.
- Optional, once: `dotnet user-secrets init --project src/Contoso.Atlas.Indexer`. The baseline needs no secrets;
  from Chapter 9 the graph-store password goes into user-secrets or an environment variable.

## Run it

From the repository root:

```bash
dotnet run --project chapters/Chapter02-Vector-RAG-Baseline -- baseline --k 5 --k 20
dotnet run --project chapters/Chapter02-Vector-RAG-Baseline -- summarize
```

`baseline` first makes the "first contact" call from Listing 2.4 (one sentence and two token counts), then
prints the document and chunk counts, embeds the corpus once and asks all seven questions at the first k before
any at the next. It writes `captures/baseline-k5.jsonl` and `captures/baseline-k20.jsonl`: a header line (models
and digests, Ollama version, the loaded context from `/api/ps`, temperature, no seed, the o200k tokenizer, the
machine, the corpus version, chunk size and overlap, k) followed by one `BaselineLogEntry` per line.

`summarize` reads every `captures/baseline-k*.jsonl` and prints, per question and k, the distinct documents
retrieved, the seen ratio (`InputTokenCount / EstimatedPromptTokens`) and whether the entry is flagged as
possibly truncated (ratio below 0.8 or no reported count).

## Settings

`appsettings.json` sets `Atlas:Models:Chat` (`qwen3:8b`), `Atlas:Models:Embedding` (`nomic-embed-text`) and
`Atlas:Chunking:Size`/`Overlap` (600/100). Override any of them from the shell with `__` for `:`, for example
`Atlas__Chunking__Size=1200` (Exercise 3) or `Atlas__Models__Chat=atlas-qwen3-16k` (Chapter 3).

## Notes

- The repository's corpus is a 52-document sample, so the chunk count is far below the ~3,800 the book projects
  for the full corpus.
- `num_ctx` is deliberately not set in this chapter's code; Section 2.6 and Chapter 3 explain why. At the
  `chapter-03` tag and later, `BaselineRag` sends `num_ctx` 16384.
- The in-memory store is rebuilt on every run, so every run re-embeds the corpus. Its search latency isn't logged.
