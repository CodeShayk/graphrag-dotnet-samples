# Chapter 9 — Storing the Graph: Neo4j or PostgreSQL

The lab loads Chapter 8's resolved graph into either store through one contract, `IGraphStore`, twice, and checks
that the second load changes nothing. It runs Tomás's two-hop Fabrikam question (Q1) in Cypher or as a recursive
CTE, and reproduces the whole-pattern `MERGE` trap on Neo4j. The stores live in `src/Contoso.Atlas.Core/Storage`:

| File | What it does | Listing |
|---|---|---|
| `Storage/IGraphStore.cs` | The contract and its records (`GraphEntity`, `GraphRelationship`, `MentionEdge`, `NeighbourhoodQuery`, `Neighbourhood`, `ProvenanceRecord`, `RelationshipKey`, `DeletionResult`) | 9.1 |
| `Storage/StorageOptions.cs`, `StorageServiceCollectionExtensions.cs` | `Atlas:Storage` (Provider, BatchSize, Neo4j, PostgreSql); `AddAtlasGraphStore` picks the backend; missing credentials fail with where to set them | 9.2, Example 9.1 |
| `Storage/Neo4j/Neo4jGraphStore.cs` | Constraints, node-first `UNWIND` upserts in managed transactions with a count check, provenance walk, neighbourhood, deletion | 9.4, 9.5, 9.6, 9.14 |
| `Storage/PostgreSql/schema.sql`, `PostgresGraphStore.cs` | Tables keyed by canonical ids; binary `COPY` into a `*_stage` temp table, then `INSERT … ON CONFLICT DO UPDATE`, one transaction per batch | 9.8, 9.9, 9.10, 9.15 |
| `Storage/ResolvedGraphMapping.cs` | Chapter 8's `ResolvedGraph` in Listing 9.1's records, with one `MENTIONS` edge per (unit, entity) | — |
| `Storage/NeighbourhoodExpander.cs` | The store-independent part of `GetNeighbourhoodAsync`: type filter and per-entity cap | — |

In this folder: `Queries/q1.cypher` (Listing 9.11), `Queries/q1.sql` (Listing 9.12), `GraphCounts.cs` (Listing 9.16,
with the whitelisted PostgreSQL counterpart), `LoadLab.cs`, `Q1Lab.cs` and `TrapLab.cs` (Example 9.2).

## Prerequisites

- Chapter 8's run: `chapters/Chapter08-Entity-Resolution/captures/graph.json` (`resolve --report`). The lab also
  reads Chapter 7's `extraction-full.jsonl` for the unit flags behind each entity when it exists, and re-chunks
  `corpus/atlas-corpus-v1.0`, which reproduces the same text-unit ids.
- Docker with Neo4j 5.26 LTS and Graph Data Science (Listing 9.3), PostgreSQL with pgvector (Listing 9.7), or both.
  No model calls.
- Credentials in user-secrets on `src/Contoso.Atlas.Indexer`, which this lab shares (`UserSecretsId`
  `contoso-atlas-indexer`), or in environment variables (`Atlas__Storage__Neo4j__Password`, …). Never in files:

  ```bash
  dotnet user-secrets set "Atlas:Storage:Neo4j:User" "neo4j" --project src/Contoso.Atlas.Indexer
  dotnet user-secrets set "Atlas:Storage:Neo4j:Password" "$ATLAS_NEO4J_PASSWORD" --project src/Contoso.Atlas.Indexer
  dotnet user-secrets set "Atlas:Storage:PostgreSql:ConnectionString" \
    "Host=localhost;Port=5432;Database=atlas;Username=postgres;Password=$ATLAS_PG_PASSWORD" \
    --project src/Contoso.Atlas.Indexer
  ```

## Run it

```bash
export Atlas__Storage__Provider=PostgreSql      # or Neo4j (the default in appsettings.json)
dotnet run --project chapters/Chapter09-Storing-the-Graph -- load --twice
dotnet run --project chapters/Chapter09-Storing-the-Graph -- q1 --vendor vendor:fabrikam-payments
dotnet run --project chapters/Chapter09-Storing-the-Graph -- trap --no-constraints
dotnet run --project chapters/Chapter09-Storing-the-Graph -- trap
```

```powershell
$env:Atlas__Storage__Provider = "PostgreSql"    # or Neo4j
dotnet run --project chapters/Chapter09-Storing-the-Graph -- load --twice
dotnet run --project chapters/Chapter09-Storing-the-Graph -- q1 --vendor vendor:fabrikam-payments
```

- `load [--twice]` calls `EnsureSchemaAsync`, loads documents, text units, entities, mentions and relationships in
  that order, and prints the elapsed time per stage, the counts (Neo4j: `Document`, `TextUnit`, `Entity`,
  `HAS_CHUNK`, `MENTIONS`, `RELATED`; PostgreSQL: the five tables) and `sum(weight)` rounded to six decimals.
  `--twice` does it all again and reports whether every count and the weight sum are identical (exit code 1 if
  not). Writes `captures/load-<provider>.json`. Timings describe a small graph with untuned batches on your
  machine; record them with your setup line.
- `q1 [--vendor <id>]` runs `Queries/q1.cypher` or `Queries/q1.sql` with the vendor id as a parameter (default
  `vendor:fabrikam-payments`) and prints service, hops, owner team, tech lead and source documents. Compare with
  Table 9.3. It writes `captures/q1-<provider>.json`; run it once per provider and the second run diffs the two
  result sets row for row, with each source list compared as a set.
- `trap [--no-constraints]` (Neo4j only) empties the graph, drops the uniqueness constraints (`--no-constraints`)
  or restores them (plain `trap`), loads the entities, then loads the extracted relationships with Example 9.2
  from two concurrent writers and counts `service:payments-gateway` nodes. Expect a count above 1 without
  constraints, and a constraint violation with them. After `--no-constraints`, run plain `trap` before `load`:
  `load` can't create the constraints while duplicates exist.

## Tests

`tests/Contoso.Atlas.Tests/Storage/StorageTests.cs` covers backend selection and missing secrets, the idempotent
statements (node-first `MERGE`, assigned weights, the `(source, target, kind)` key), the schema, invariant-culture
dates, the mapping from Chapter 8's records, the neighbourhood type filter and cap, the label and table whitelists,
the load-twice comparison and the Q1 set diff. Two round-trip tests load a small graph twice, walk provenance and
delete a document against a live store; they carry `Category=RequiresNeo4j` / `RequiresPostgres` and skip when
the store isn't configured or reachable.
