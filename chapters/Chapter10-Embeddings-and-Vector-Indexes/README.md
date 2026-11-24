# Chapter 10 — Embeddings and Vector Indexes

The lab embeds entities (with their Chapter 8 aliases) and text units with `nomic-embed-text`, stores each vector
beside the graph with the embedding space and input hash that produced it, measures recall@10 of your store's
vector index against an exact cosine pass in C#, and runs the prefix ablation in memory. The code lives in
`src/Contoso.Atlas.Core/Embeddings`:

| File | What it does | Listing |
|---|---|---|
| `EmbeddingInputs.cs` | Every input with its `search_document: ` / `search_query: ` prefix and the `Atlas:Embedding:MaxInputTokens` cap (1,400 tiktoken tokens); throws instead of trimming; SHA-256 input hash | 10.1 |
| `EmbeddingBatcher.cs` | Batches of 32 through `IEmbeddingGenerator`, count and dimension checks, normalization, renormalized count logged | 10.2 |
| `EmbeddingSpace.cs` | `EmbeddingSpace`, `EmbeddingSpaceGuard` (refuses a mixed index), `EmbeddingDigestCheck` (the served digest must equal `Atlas:Embedding:Digest`) | 10.9 |
| `EmbeddingOptions.cs`, `EmbeddingServiceCollectionExtensions.cs` | `Atlas:Embedding` (MaxInputTokens, Digest, BatchSize) and `AddAtlasEmbeddings` | — |
| `IVectorIndex.cs` | `IVectorIndex`, `VectorTarget` (`Entities`, `TextUnits`), whitelisted label/index/table names, score conversion to cosine | — |
| `Neo4j/Neo4jVectorIndex.cs` | `CREATE VECTOR INDEX`, the matched `UNWIND` write with a count check, `queryNodes` with 3 × k candidates on 5.26 LTS, the `CYPHER 25` `SEARCH` variant on 2026.01+ | 10.3, 10.4, 10.5 |
| `PostgreSql/vectors.sql`, `PostgresVectorIndex.cs` | The extension, vector columns and HNSW indexes; `SET LOCAL hnsw.ef_search = 100`; ascending `<=>`; the seeds-plus-relationships query | 10.6, 10.7 |

`AddAtlasGraphStore` (Chapter 9) now also registers the `IVectorIndex` for the selected backend and builds the
`NpgsqlDataSource` with `UseVector()`. `VectorDataLab.cs` in this folder is Listing 10.8 (the
`CommunityToolkit.VectorData.PgVector` connector, namespace `CommunityToolkit.VectorData.PgVector`); no command
calls it, because Atlas's graph-adjacent vectors go through `IVectorIndex`.

## Prerequisites

- Chapter 9's `load` on the backend you choose (vectors are written onto existing nodes or rows), and Chapter 8's
  `graph.json` for the aliases.
- Ollama with `nomic-embed-text`, and its digest recorded: set `Atlas__Embedding__Digest` (or the key in
  `appsettings.json`) to the first 12 hex characters `ollama list` shows. `embed` refuses to run when the digest
  Ollama serves differs, because new weights mean a new embedding space.
- `recall` needs the store and Ollama; `prefixes` needs only Ollama and `graph.json` (it runs in memory).

## Run it

```bash
export Atlas__Storage__Provider=PostgreSql   # or Neo4j
dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- embed --target entities
dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- recall --queries 30 --k 10
dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- prefixes --query pay-gw --query ROS --query route-opt
```

```powershell
$env:Atlas__Storage__Provider = "PostgreSql"   # or "Neo4j"
dotnet run --project chapters/Chapter10-Embeddings-and-Vector-Indexes -- embed
```

- `embed [--target entities|text-units]` (both targets without `--target`) creates the indexes, skips every row
  whose stored input hash and space already match (the stored vector is the cache), embeds the rest and writes
  them. It prints what it embedded and skipped, the longest input, and *r_nomic*, the ratio of Ollama's
  `prompt_eval_count` to tiktoken's count on a sample of up to 16 inputs, with the cap that ratio suggests. The
  batcher's log line reports how many vectors weren't already unit length. Writes `captures/embed-<provider>.json`.
- `recall --queries 30 --k 10` runs `EmbeddingSpaceGuard`, then the first 30 queries in `recall-queries.txt`
  (service names, aliases and plain descriptions) through the entity index with Atlas's own settings and through
  a brute-force `TensorPrimitives.CosineSimilarity` pass over the stored vectors. It prints recall@10 per query,
  the mean, the lowest value and how many queries fell below 1.0. Writes `captures/recall-<provider>.json`.
- `prefixes --query …` embeds every entity input with and without the prefixes, entirely in memory, and prints
  the rank of each entity that carries the query as one of its names under both conventions. The stored index
  keeps a single space, so the guard still passes afterwards. Writes `captures/prefixes.json`.

Record every number with your setup line (GPU, `nomic-embed-text` v1.5 and its digest, store and version,
atlas-corpus v1.0). On an entity set this small a recall of 1.0 is likely and says nothing about larger corpora.

## Tests

`tests/Contoso.Atlas.Tests/Embeddings/EmbeddingTests.cs` covers Example 10.1's input, the cap, batching and the
shape checks, normalization, the space string, the guard and the digest check, score conversion, the whitelisted
targets, both stores' statements (operator and sort direction included), registration and recall@k. Two round
trips against a live store carry `Category=RequiresNeo4j` / `RequiresPostgres`.
