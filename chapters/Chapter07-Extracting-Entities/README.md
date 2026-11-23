# Chapter 7 — Extracting Entities and Relationships with an LLM

The lab turns text units into validated entities, relationships and claims on the keyed `extraction` client
(`atlas-qwen3-8k`, `num_ctx` 8192, thinking off), adds one gleaning pass, flags instruction-like text, and scores the
result on a labelled sample. The extraction code lives in `src/Contoso.Atlas.Core/Extraction`:

| File | What it does | Listing |
|---|---|---|
| `ExtractionResult.cs` | `EntityTypes`, `ExtractedEntity`, `ExtractedRelationship`, `ExtractionResult` with schema descriptions | 7.1 |
| `ExtractionPrompts.cs` | System prompt plus `<context>` / `<excerpt>` user message, tags neutralized; loads the four prompt files | 7.3 |
| `ExtractionValidator.cs` | Names in the excerpt, listed types, declared endpoints, strength clamped; `Collapse`; claim checks | 7.4 |
| `EntityExtractor.cs` | One attempt (probe, finish reason, parse with a counted thinking strip), correction turn, halve, quarantine, timeout; claims pass | 7.5, 7.6 |
| `EntityExtractor.Gleaning.cs` | `ContinuationAnswer`, `GleanAsync` (merge then validate; continuation check at `MaxOutputTokens` 32), `Merge` | 7.8 |
| `InjectionHeuristics.cs` | Unit, entity and relationship flags; `MatchedPhrases` for the flags command | 7.10 |
| `ExtractedClaim.cs`, `ExtractionRecords.cs`, `UnitSplitter.cs` | Claims and `ClaimResult`; `ExtractionOptions` (`Atlas:Extraction:Gleanings`), `Attempt`, `UnitExtraction`, `ExtractionTrace`; `UnitSplitter.Halve` | 7.5–7.6 |

The prompts are `prompts/extraction@v1.txt` (Listing 7.2), `prompts/gleaning@v1.txt` and
`prompts/continuation@v1.txt` (Listing 7.7) and `prompts/claims@v1.txt` (Listing 7.9). `UnitText` (context line and
body of a unit) is in `src/Contoso.Atlas.Core/Chunking`. Chapter 4's draft `ExtractionResult.Validate()` stays in
`ExtractionResult.Draft.cs` so Chapter 4's lab still runs; the extractor uses `ExtractionValidator`.

## Prerequisites

- `extract`: Ollama with `atlas-qwen3-8k` (Chapter 3), started with two slots (`OLLAMA_NUM_PARALLEL=2`), and the
  digest set: `export Atlas__Llm__extraction__Digest="<atlas-qwen3-8k digest>"` (PowerShell:
  `$env:Atlas__Llm__extraction__Digest = "..."`). The extractor runs two units at a time.
- `score` and `flags`: .NET only. No Neo4j or PostgreSQL anywhere in this chapter.

## Run it

From the repository root (bash and PowerShell alike):

```bash
dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --sample 40 --gleanings 0
dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --sample 40 --gleanings 1
dotnet run --project chapters/Chapter07-Extracting-Entities -- score --labels tests/Contoso.Atlas.Tests/Labels
dotnet run --project chapters/Chapter07-Extracting-Entities -- flags --corpus corpus/atlas-corpus-v1.0
dotnet run --project chapters/Chapter07-Extracting-Entities -- extract --corpus corpus/atlas-corpus-v1.0 --gleanings 1
```

- `extract --sample 40` draws 40 units with seed 42 across the six document types (WIKI-0457 excluded) and always
  extracts WIKI-0457's units as well, reported separately. It writes `captures/extract-sample40-g<n>.jsonl` (setup
  line, then one record per unit: result, first-pass result, claims with unit id and document source date, flags,
  raw replies, calls, tokens, drops) and prints the columns of Table 7.3: entities and relationships per unit by
  type, invalid-output rate by reason, drops by reason, the `stripped` count, few-shot name hits in raw replies,
  claims, the WIKI-0457 flags and whether its claim reached a description, and time and tokens per call.
- `score` scores every `extract-sample*` capture against `tests/Contoso.Atlas.Tests/Labels/extraction-sample.json`:
  entity and relationship precision and recall over kept items, direction errors and the invalid-output rate. A
  gleaning-1 run is also scored on its first pass from the same conversation, the tighter comparison.
- `flags` chunks the corpus and runs only the unit-level regex: flagged units outside WIKI-0457 divided by all units,
  with the phrases that matched. No model calls.
- `extract --corpus` is the full run Chapter 8 starts from: `captures/extraction-full.jsonl`, with quarantined units
  (reason and raw reply) also in `captures/quarantine-full.jsonl`.

**Sample counts.** The repository's corpus is a 52-document sample (51 distinct documents, 51 units at 600/100), so
the 40-unit sample is most of it, the full run is 51 units rather than thousands, and the WIKI-0457 page is one unit.
Every number the lab prints describes this sample, `qwen3:8b` and your machine.

## The labelled sample

`tests/Contoso.Atlas.Tests/Labels/extraction-sample.json` holds the 40 units the `extract --sample 40` draw selects
(chunker@v1, 600/100, seed 42): for each unit, the entities and relationships its body supports, names as written,
accepted alias spellings, and the accepted types (a table's infrastructure rows, such as "Refund queue", accept
`SERVICE` or `TECHNOLOGY`). Relationships follow rule 4's direction. The labels were written from the unit text
without model output in view, and `extraction@v1` was not tuned on them. A test checks that the labels still match
the chunker's sample and that every labelled name occurs in its unit's body; if you change the chunker, relabel.
