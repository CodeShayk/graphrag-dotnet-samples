# Chapter 8 — Entity Resolution and Graph Construction

The lab resolves Chapter 7's extracted entities (mentions: one entity in one text unit) to canonical ids through
four tiers, logs every merge with its evidence, and builds the resolved graph Chapter 9 loads. The code lives in
`src/Contoso.Atlas.Core/Resolution`:

| File | What it does | Listing |
|---|---|---|
| `EntityNameNormalizer.cs` | Normalized names and `<type>:<kebab-name>` entity ids (tier 1) | 8.1 |
| `AliasTable.cs` | Scoped alias rows with evidence; `Resolve`, `HasRowFor`, `ScopedHomonyms` (tier 2) | 8.2 |
| `CandidateScorer.cs` | Support, initials, qualifier conflicts, cosine, the three decision bands (tier 3) | 8.3 |
| `Adjudicator.cs`, `ResolutionPrompts.cs` | Typed `same` / `different` / `unsure` verdicts; anything unparseable is `unsure` (tier 4); prompt rendering with tags neutralized | 8.5 |
| `MergeLog.cs` | `Mention`, merge-log entries, keep-apart records, undo | 8.6 |
| `DescriptionSummarizer.cs` | Batches under 4,000 tokens, summary of summaries; a suspect truncation-probe verdict discards the reply and throws `SummarizationTruncatedException` (no retry) | 8.9 |
| `RelationshipAggregator.cs` | Self-loops dropped, majority direction, strength summed per text unit, overlap re-reads counted once | 8.10 |
| `Timelines.cs` | Dated relationships, inferred interval ends, as-of lookups | 8.11 |
| `EntityResolver.cs`, `GraphBuilder.cs`, `ThresholdCalibrator.cs` | The four tiers end to end (blocking within type, survivor = most mentions then ordinal id, possible-homonym report); the resolved graph (descriptions, weights, `RELATED` kinds `""` / `OWNS` / `LEADS` / `MEMBER_OF`, degree, flags, `aclGroups`); threshold calibration on labelled pairs with a seeded held-out half | — |

The prompts are `prompts/adjudication@v1.txt` (Listing 8.4) and `prompts/summarize-descriptions@v1.txt`
(Listing 8.8), both on the keyed `extraction` client. The curated alias file the lab reads is
`corpus/atlas-corpus-v1.0/aliases.json` (Example 8.1): every row carries evidence (document id and verbatim quote),
the two ROS rows are scoped by `exceptInDocuments` / `onlyInDocuments` (WIKI-0142 is the 2023 Return Order Service
page), and DW is accepted only in the notes its row lists. The labelled pairs for threshold calibration are in
`tests/Contoso.Atlas.Tests/Labels/resolution-pairs.json` (tier-1 ids, `match` true or false).

## Prerequisites

- Chapter 7's full run: `dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --corpus corpus/atlas-corpus-v1.0 --gleanings 1`,
  which writes `chapters/Chapter07-Extracting-Entities/captures/extraction-full.jsonl`.
- `resolve`: Ollama with `atlas-qwen3-8k` (adjudication, summaries) and `nomic-embed-text` (tier 3), and
  `Atlas__Llm__extraction__Digest` set as in Chapter 4. `merge-log` and `show` read this lab's captures and need
  nothing else. No Neo4j or PostgreSQL yet (Chapter 9).

## Run it

From the repository root (bash and PowerShell alike):

```bash
dotnet run --project chapters/Chapter08-Entity-Resolution -- resolve --report
dotnet run --project chapters/Chapter08-Entity-Resolution -- merge-log --entity service:route-optimizer
dotnet run --project chapters/Chapter08-Entity-Resolution -- show --entity service:return-order-service
```

- `resolve` prints the node count after each tier with its merges, the thresholds (calibrated on the labelled
  pairs that occur in your run, else the `Atlas:Resolution` fallbacks in `appsettings.json`) and the embedding,
  adjudication and summarization call counts. It writes `captures/merge-log.jsonl` (JSON lines), `review.jsonl`,
  `pairs.jsonl` (every blocked pair with cosine and signals) and `graph.json`. With `--report` it also prints the
  calibration (pairs that set each threshold, wrong and missed merges on the held-out half), the documents behind
  `service:ros` before tier 2, possible homonyms, the review file, Q3's incidents and Q4's as-of lookups, and writes
  `captures/resolution-report.json`. A rerun keeps the log's earlier `different` verdicts and undone merges.
- `merge-log --entity <id>` prints every entry for the entity and anything merged into it: tier, cosine or verdict,
  reason, evidence documents and moved mentions.
- `show --entity <id>` prints the resolved entity with its spellings, description, degree, `aclGroups`, provenance
  and relationships, and whether any merge-log entry links it to `service:route-optimizer` (step 4 of the lab).

**Sample counts.** The input is Chapter 7's run over the 52-document sample (51 units), so node counts, call counts
and calibration sizes are small; they belong to your extraction run, as the chapter says.
