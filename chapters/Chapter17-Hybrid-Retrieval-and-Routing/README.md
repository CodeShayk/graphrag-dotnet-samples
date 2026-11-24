# Chapter 17 — Hybrid Retrieval, Routing and Answer Quality

The lab builds the keyword index on your store, routes the seven signature questions, asks Leah's ADR-0051 question
through the fused retrieval, and asks a question the corpus can't answer so you can see the refusal and what it
searched. `POST /api/ask` and `POST /api/ask/{mode}` in `src/Contoso.Atlas.Api` run the same pipeline.

| File | What it does | Listing |
|---|---|---|
| `src/Contoso.Atlas.Core/Storage/Neo4j/Neo4jGraphStore.Keyword.cs` | The `text_unit_text` full-text index (run by `EnsureSchemaAsync`) and the scope-filtered keyword query | 17.1 |
| `src/Contoso.Atlas.Core/Search/Hybrid/KeywordQuery.cs` | Identifiers and terms from the question, Lucene escaping, the `websearch_to_tsquery` strings | 17.2 |
| `src/Contoso.Atlas.Core/Storage/PostgreSql/schema.sql`, `PostgresGraphStore.Keyword.cs` | The generated `tsvector` column, its GIN index and the keyword query that sorts identifier matches first | 17.3 |
| `src/Contoso.Atlas.Core/Search/Hybrid/ReciprocalRankFusion.cs`, `HybridRetriever.cs` | RRF over the vector, keyword and graph legs (`Atlas:Search:Hybrid`: CandidatesPerLeg 20, RrfK 60); keyword hits naming the question's identifier are pinned ahead | 17.4 |
| `src/Contoso.Atlas.Core/Search/Routing/RuleRouter.cs`, `QuestionRouter.cs`, `prompts/router@v1.txt` | Rules first, the classifier on the answering client for the rest, a forced mode for `/api/ask/{mode}`, a `route.decision` log line | 17.5, 17.6 |
| `src/Contoso.Atlas.Core/Storage/PostgreSql/query-role.sql` | The read-only `atlas_query` role | 17.7 |
| `prompts/text-to-sql@v1.txt`, `Search/Query/GeneratedQueryRunner.cs`, `QueryGuard.cs`, `TextToQuery.cs` | Generated SQL under the guard, on the keyed `"query"` data source, with a timeout and a row cap (`Atlas:Search:Query`) | 17.8, 17.9 |
| `prompts/template-select@v1.txt`, `Search/Query/QueryTemplates.cs` | Neo4j's alternative: a fixed template registry (`dependents-within-two-hops` and two more) | Example 17.1 |
| `src/Contoso.Atlas.Core/Search/Quality/CitationGate.cs`, `AliasAnchorExtractor.cs` | The citation gate every mode ends at, with anchors from identifiers and the alias table | 17.10 |
| `src/Contoso.Atlas.Core/Search/Routing/AskService.cs`, `AskModes.cs` | Route, prepare, one answering call, the gate, and a refusal that lists the route, seeds and searched documents; global search, DRIFT and the vector baseline are operator-only | 17.5 |

## Prerequisites

- Chapter 13's index on Neo4j or PostgreSQL, with the storage secrets in user-secrets on `src/Contoso.Atlas.Indexer`
  (the lab) and on `src/Contoso.Atlas.Api` (the API).
- Ollama with `atlas-qwen3-16k` and `nomic-embed-text`, every `Atlas__Llm__<key>__Digest` and
  `Atlas__Embedding__Digest` set, for `route` (when a question needs the classifier), `ask` and `query`.
  `fulltext` and `keyword` need only the store.
- For `query` on PostgreSQL: run `src/Contoso.Atlas.Core/Storage/PostgreSql/query-role.sql` once as an administrator,
  set the role's password from a secret (`ALTER ROLE atlas_query PASSWORD ...`), and store the role's connection
  string with
  `dotnet user-secrets set "Atlas:Storage:PostgreSql:QueryConnectionString" "Host=localhost;Username=atlas_query;Password=...;Database=atlas" --project src/Contoso.Atlas.Indexer`.

## Run it (Listing 17.11; the same commands work in bash and PowerShell)

```bash
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- fulltext --ensure
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- route --all
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- keyword --query "ADR-0051"
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- ask --question "What did ADR-0051 change in how we call vendors?"
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- keyword --query "Lisbon warehouse"
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- ask --question "What is the on-call rotation for the Lisbon warehouse?"
```

The operator text-to-query tool (Section 17.4) is a separate command:

```bash
dotnet run --project chapters/Chapter17-Hybrid-Retrieval-and-Routing -- query --question "How many relationships does PaymentsGateway have, and through which teams?"
```

`route` prints, for each question, the mode, the question type, whether a rule or the classifier decided, the reason
and whether identifiers are pinned, and compares them with Table 17.1. `ask` prints the route, the fusion trace
(pinned units and each unit's rank per leg), the gated answer, its sources, the seeds, the searched documents and the
gate counters (kept, unsupplied, unsupported, unanchored, uncited). Every command writes a JSON capture to
`captures/`. Run Q5 and Q6 three times each (`route --question q5`): the classifier can change its mind.

Through the API (`dotnet run --project src/Contoso.Atlas.Api`):

```bash
curl -s -X POST http://localhost:5000/api/ask -H "Content-Type: application/json" -d '{"question":"What did ADR-0051 change in how we call vendors?"}'
curl -s -X POST http://localhost:5000/api/ask/local -H "Content-Type: application/json" -d '{"question":"If Fabrikam Payments goes down, what breaks?"}'
```

Use the port `dotnet run` prints. Any mode other than `vector`, `local`, `global` or `drift` returns 400. Until
Chapter 19 adds authentication, the API treats an unauthenticated caller as an operator in the Development
environment only.

Nothing here was captured for the book: record your own results with the setup line, on atlas-corpus v1.0 on your
machine. Seven questions are a sanity check of the rules, not a measure of routing accuracy.
