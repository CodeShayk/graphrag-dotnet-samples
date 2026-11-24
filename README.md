# GraphRAG in Action — companion code (Contoso Atlas)

This repository is the companion code for *GraphRAG in Action*. It builds **Contoso Atlas**, an assistant that
answers questions over Contoso Logistics' engineering documents with local models, chapter by chapter: from a plain
vector-RAG baseline (Chapter 2) to a routed GraphRAG service under Aspire (Chapter 21). Everything runs locally on
Ollama. Contoso, its people, services, vendors and documents are fictional.

A git tag marks the state of the repository at the end of each chapter (`chapter-01`, `chapter-02`, ...), so you
can check out any checkpoint:

```bash
git checkout chapter-02
```

## Prerequisites

- **.NET 10 SDK** (`global.json` pins 10.0.100 and rolls forward to later feature bands).
- **Ollama 0.40.x** (from Chapter 2; the book was written against the 0.40.x line, so pin one 0.40.x release, as
  Appendix A explains) on `http://localhost:11434`, with the two models the book uses:

  ```bash
  ollama pull qwen3:8b
  ollama pull nomic-embed-text
  ```

  Start the server with two slots and cloud models off (`OLLAMA_NUM_PARALLEL=2`, `OLLAMA_NO_CLOUD=1`; Chapter 3).
- **Docker** (from Chapter 9) for Neo4j and PostgreSQL. Their passwords come from `dotnet user-secrets` or
  environment variables, never from `appsettings.json`.

## Build and test

```bash
dotnet build GraphRagInAction.sln -c Release
dotnet test GraphRagInAction.sln --filter "Category!=RequiresOllama&Category!=RequiresNeo4j&Category!=RequiresPostgres"
```

The default test run is offline and deterministic. Tests that need a live service carry the trait
`Category=RequiresOllama`, `RequiresNeo4j` or `RequiresPostgres`; run them by dropping that part of the filter
once the service is up.

## Layout

```text
global.json                  .NET 10 SDK pin
Directory.Build.props        net10.0, C# 14, nullable, warnings as errors
Directory.Packages.props     every package version (central package management)
GraphRagInAction.sln
corpus/atlas-corpus-v1.0/    the sample corpus (52 documents; see corpus/README.md)
corpus/atlas-corpus-v1.1/    Chapter 13's delta: 6 added, 3 changed, WIKI-0311 deleted
prompts/                     versioned prompt files, e.g. baseline-answer@v1.txt
modelfiles/                  Ollama Modelfiles for the derived models (Chapter 3; the judge from Chapter 18)
eval/                        Chapter 18's question set and judge labels; eval/runs/ (git-ignored) holds evaluation runs
src/
  Contoso.Atlas.Core/          options, baseline, LLM clients, and later parsing, chunking, extraction, storage, search
  Contoso.Atlas.Indexer/       indexing host (pipeline from Chapter 13)
  Contoso.Atlas.Api/           query host (endpoints from Chapters 13-19)
  Contoso.Atlas.ServiceDefaults/ OpenTelemetry, health checks, resilience defaults
  Contoso.Atlas.AppHost/       Aspire 13.x AppHost: Ollama, the graph store, the API and the Indexer (Chapter 19)
tests/Contoso.Atlas.Tests/   unit, golden-file and integration tests (Golden/, Labels/)
chapters/ChapterNN-<slug>/   one small lab console per chapter, with README.md, appsettings.json and captures/
tools/CorpusGenerator/       regenerates the sample corpus's Word and PDF files from text sources
```

Each lab references only `src/` projects. Run it from the repository root with
`dotnet run --project chapters/<folder> -- <command> [options]`; `--help` lists its commands. A lab runs inside
its own folder (so it reads its own `appsettings.json`), and relative paths you pass to it are resolved against
the repository root. Settings can be overridden with environment variables, using `__` for `:`
(`Atlas__Models__Chat=atlas-qwen3-16k`). Lab output goes to the lab's `captures/` folder, which git ignores
apart from its `.gitkeep`.

## Chapters

| Chapter | Folder | Commands | Needs |
|---|---|---|---|
| 1 Why Vector Search Isn't Enough | `chapters/Chapter01-Why-Vector-Search-Isnt-Enough` | `inventory` | — |
| 2 A Vector-RAG Baseline for Atlas | `chapters/Chapter02-Vector-RAG-Baseline` | `baseline --k 5 --k 20`, `summarize` | Ollama (`qwen3:8b`, `nomic-embed-text`) for `baseline` |
| 3 Running Models Locally with Ollama | `chapters/Chapter03-Running-Models-Locally` | `throughput --slots N --model <tag> --num-ctx N`, `canary --model <tag> --num-ctx N`, `probe` | Ollama for `throughput` and `canary`; `probe` reads Chapter 2's k=20 log |
| 4 Provider-Agnostic AI Clients with Microsoft.Extensions.AI | `chapters/Chapter04-Provider-Agnostic-Clients` | `cache`, `swap` | Ollama with `atlas-qwen3-8k` / `atlas-qwen3-16k`; digests in `Atlas:Llm:<key>:Digest` |
| 5 Parsing and Normalizing the Corpus | `chapters/Chapter05-Parsing-and-Normalizing` | `parse --corpus <folder> --report` | — |
| 6 Chunking into Text Units | `chapters/Chapter06-Chunking-into-Text-Units` | `chunk --corpus <folder> --size N --overlap N`, `mismatch --sample N --seed N` | Ollama with `atlas-qwen3-8k` for `mismatch` |
| 7 Extracting Entities and Relationships with an LLM | `chapters/Chapter07-Extracting-Entities` | `extract --sample N --gleanings 0\|1`, `extract --corpus <folder> --gleanings 1`, `score --labels <folder>`, `flags --corpus <folder>` | Ollama with `atlas-qwen3-8k` for `extract` |
| 8 Entity Resolution and Graph Construction | `chapters/Chapter08-Entity-Resolution` | `resolve --report`, `merge-log --entity <id>`, `show --entity <id>` | Chapter 7's full run; Ollama with `atlas-qwen3-8k` and `nomic-embed-text` for `resolve` |
| 9 Storing the Graph: Neo4j or PostgreSQL | `chapters/Chapter09-Storing-the-Graph` | `load [--twice]`, `q1 [--vendor <id>]`, `trap [--no-constraints]` | Chapter 8's `graph.json`; Neo4j 5.26 LTS or PostgreSQL with pgvector (Docker), credentials in user-secrets on `src/Contoso.Atlas.Indexer` |
| 10 Embeddings and Vector Indexes | `chapters/Chapter10-Embeddings-and-Vector-Indexes` | `embed [--target entities\|text-units]`, `recall --queries N --k K`, `prefixes --query <text>...` | Chapter 9's load; Ollama with `nomic-embed-text` and `Atlas:Embedding:Digest` set; `prefixes` needs no store |
| 11 Detecting Communities with Leiden | `chapters/Chapter11-Detecting-Communities` | `cluster --seed N --out <file>`, `diff <a> <b>`, `inspect --level L --top N` | Chapter 9's load; Neo4j with Graph Data Science, or PostgreSQL (in-process Leiden) |
| 12 Writing Community Reports | `chapters/Chapter12-Community-Reports` | `reports --level L`, `check-citations --level L`, `scan --all-levels` | Chapter 11's hierarchy in the store; Ollama with `atlas-qwen3-8k` and `nomic-embed-text` (both digests set) for `reports` |
| 13 Orchestrating Indexing: Resumable Runs and Incremental Updates | `chapters/Chapter13-Orchestrating-Indexing` | `index --corpus <folder>`, `index --resume <run>`, `index --replay <run>`, `update --corpus <folder> --previous <run>`, `changes --run <run> --document <DOC-id>` | Ollama with `atlas-qwen3-8k` and `nomic-embed-text` (every digest set); Neo4j or PostgreSQL |
| 14 Local Search | `chapters/Chapter14-Local-Search` | `ask --question q1\|q3\|q4\|"free text" [--compare-baseline] [--top-k-entities N] [--hub-cap N]` | Chapter 13's index; Ollama with `atlas-qwen3-16k` and `nomic-embed-text` (digests set); Neo4j or PostgreSQL |
| 15 Global Search | `chapters/Chapter15-Global-Search` | `plan --levels`, `ask --question q2 --level N [--dynamic] [--no-cache]`, `classify --type postmortem`, `counts --year 2025 --scope eng-all` | Chapter 13's communities and reports; Ollama with `atlas-qwen3-16k` for `ask`, `atlas-qwen3-8k` for `classify`; Neo4j or PostgreSQL |
| 16 DRIFT Search | `chapters/Chapter16-DRIFT-Search` | `ask --question q7 --depth N` (with `Atlas__Llm__answering__Seed`) | Chapter 13's index with report vectors; Ollama with `atlas-qwen3-16k` and `nomic-embed-text`; Neo4j or PostgreSQL |
| 17 Hybrid Retrieval, Routing and Answer Quality | `chapters/Chapter17-Hybrid-Retrieval-and-Routing` | `fulltext --ensure`, `route --all`, `keyword --query <text>`, `ask --question <text>`, `query --question <text>` | Chapter 13's index; Neo4j or PostgreSQL; Ollama with `atlas-qwen3-16k` and `nomic-embed-text` for `route` (classifier), `ask` and `query`; `query` on PostgreSQL needs the `atlas_query` role |
| 18 Evaluating GraphRAG Against the Baseline | `chapters/Chapter18-Evaluation` | `answer --questions eval/questions@v1.json --configs "vector,local,global,routed" --seeds "42,7,11" [--run eval-rN]`, `judge --run eval-rN`, `report --run eval-rN` | Chapter 13's index; Neo4j or PostgreSQL; Ollama with `atlas-qwen3-16k` and `nomic-embed-text` for `answer`, `atlas-judge-16k` (`gemma3:12b`) for `judge` |
| 19 Serving Atlas in Production | `chapters/Chapter19-Serving-Atlas` (the service: `src/Contoso.Atlas.AppHost`) | `stream --question q1 [--mode global] [--cancel-after 5s] [--ignore-cancellation]` | Docker with GPU passthrough; the AppHost starts Ollama, Neo4j or PostgreSQL, the API and the Indexer |
| 20 Security, Privacy and Governance | `chapters/Chapter20-Security-and-Governance` | `gate --run atlas-index-r3 --previous atlas-index-r1`, `ask --question q5 --as samir\|priya\|tomas [--show-artifacts]`, `scan [--all-levels] [--include-variants] [--include-files]` | atlas-index-r3 in its own store; Neo4j or PostgreSQL; Ollama with `atlas-qwen3-16k` and `nomic-embed-text` for `ask` and the gate |
| 21 Atlas End to End | `chapters/Chapter21-Atlas-End-to-End` | `seven --run atlas-index-r4` (after Listing 21.1's update and gate) | The service from Chapter 19 with atlas-index-r4 published and the baseline on atlas-corpus v1.1 |
