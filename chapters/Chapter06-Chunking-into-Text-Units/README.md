# Chapter 6 — Chunking into Text Units

The lab cuts every distinct document from Chapter 5 into text units with `StructureAwareChunker` and measures how
far the tiktoken (o200k) counts the packer uses sit from the counts `qwen3:8b` reports. The chunking code lives in
`src/Contoso.Atlas.Core/Chunking`:

| File | What it does | Listing |
|---|---|---|
| `TextUnit.cs` | The unit contract: id, document, index, text, hashes, token and overlap counts, section paths, pages, ACL group, chunker version | 6.1 |
| `TokenCounter.cs` | One place to count tokens (`Tokenizer.CountTokens`), registered as a singleton by `AddAtlasChunking` | 6.2 |
| `StructureAwareChunker.cs` | Sections first, then blocks, then sentences; tables whole up to the budget, else split between rows; a context line opens every unit; overlap only after a sentence split; `chunker@v1` | 6.4, 6.5, 6.6, 6.8 |
| `TextUnitId.cs` | `ContentHash` and the 16-hex-character id over `{documentId}:{chunkIndex}:{contentHash}` | 6.7 |
| `UnitText.cs` | The context line and the body of a unit's text (Chapter 7 puts them in separate tags) | — |

`MismatchLab.cs` in this folder is Listing 6.3. It runs on the keyed client `extraction-uncached`, registered by
`AddAtlasUncachedChatClient("extraction")` (`src/Contoso.Atlas.Core/Llm`): Chapter 4's extraction options layer
(`atlas-qwen3-8k`, `num_ctx` 8192, thinking off, temperature 0, seed 42) without the response cache, which would
replay the first call's usage.

## Prerequisites

- `chunk`: .NET 10 SDK only.
- `mismatch`: Ollama with `atlas-qwen3-8k` (Chapter 3) and its digest set, as in Chapter 4:
  `export Atlas__Llm__extraction__Digest="<atlas-qwen3-8k digest>"` (PowerShell: `$env:Atlas__Llm__extraction__Digest = "..."`).
  No Neo4j or PostgreSQL.

## Run it

From the repository root (bash and PowerShell alike):

```bash
dotnet run --project chapters/Chapter06-Chunking-into-Text-Units -- chunk --corpus corpus/atlas-corpus-v1.0 --size 600 --overlap 100
dotnet run --project chapters/Chapter06-Chunking-into-Text-Units -- chunk --corpus corpus/atlas-corpus-v1.0 --size 1200 --overlap 100
dotnet run --project chapters/Chapter06-Chunking-into-Text-Units -- mismatch --sample 50 --seed 42
```

- `chunk` prints unit counts per document type, the mean fill (tokens per unit divided by the size), units over
  budget, total overlap tokens and the projected extraction calls (first pass plus one gleaning, 2n). It then checks
  every runbook table with a `Dependency=` column: the command exits non-zero if any row was cut or any dependency
  table spans more than one unit, and it names the two Q1 tables (RB-refund-worker, RB-carrier-portal) with the unit
  that holds each. The units go to `captures/units-<size>-<overlap>.jsonl` (camelCase JSON, setup line first).
- `mismatch` draws a seeded sample across the six document types, sends `"ok"` twice through `extraction-uncached`
  (the Pitfall's prefix-reuse check), then runs `MismatchLab` (one more `"ok"` for the template overhead and one call
  per unit, each with `MaxOutputTokens = 1`). It prints the minimum, median and maximum ratio per document type, the
  budget factor for Chapter 7 (largest ratio plus 10-20%) and a replacement for Chapter 2's `MinSeenRatio` floor,
  and writes the rows to `captures/mismatch-<n>-seed<seed>.json`.

**Sample counts.** The sample corpus has 51 distinct documents, and every one of them is shorter than a 600-token
unit, so `chunk` reports 51 units at both sizes (one per document) and the projected calls are 102, not the book's
thousands. The mismatch sample therefore holds all 51 units minus one, drawn across types. The splitting rules
(sentence splits with overlap, row-group splits, early closes for sections and tables) are exercised by the unit
tests in `tests/Contoso.Atlas.Tests/Chunking/ChunkingTests.cs`, which chunk at smaller sizes; set `--size 200
--overlap 40` to see them on the corpus. `--overlap 0` is accepted for Exercise 1.

## Settings

`appsettings.json` sets `Atlas:Chunking:Size`/`Overlap` (600 / 100) and Chapter 4's `Atlas:Models` and
`Atlas:Llm:<key>` settings for the mismatch run. `--size` and `--overlap` override the chunking settings for one run.
