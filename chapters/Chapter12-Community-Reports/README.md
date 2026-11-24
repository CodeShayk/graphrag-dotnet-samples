# Chapter 12 — Writing Community Reports

The lab writes a report for every community a level read takes, leaves first, each fitted to the 8,192-token
loaded context of `atlas-qwen3-8k`, resolves every finding's handles to stored relationship and text-unit ids,
stores and embeds the reports, checks their citations against the store, and scans them for the WIKI-0457
injection. The code lives in `src/Contoso.Atlas.Core/Reports`:

| File | What it does | Listing |
|---|---|---|
| `CommunityReport.cs` | `FindingDraft` and `ReportDraft` (what the model fills, handles only), `Finding` and `CommunityReport` (what Atlas stores) | 12.1 |
| `prompts/community-report@v1.txt`, `ReportPrompt.cs` | The prompt as the system message, the `<community>` rows as the user message; `Version` from the first line; `FindingsJson`; `ReportBudget` (Table 12.2's arithmetic) | 12.2 |
| `ReportContextBuilder.cs` | Relationships ranked by combined endpoint degree, then weight, then ordinal ids; each with its undescribed endpoints; leftover entities last; `Trimmed` at the budget; the four-argument overload puts substituted child reports first as S rows; `<community>` tags neutralized | 12.3 |
| `ReportGenerator.cs` | Finest level first, two at a time; substitution of the largest children's reports; one retry at ¾ of the budget, then quarantine; never repairs a cut-off reply; stores each level before the next | 12.4 |
| `CitationResolver.cs` | R and S handles to `"{SourceId}\|{TargetId}\|{Kind}"` keys and text units; unsupplied, entity-cited and unsupported counts; documents and access groups from `GetProvenanceAsync` once per member; flags; `MembershipHash` | 12.5 |
| `ReportRunLog.cs` | Per-call records and citation counts for the lab; `IReportQuarantine` with a log-only and a JSON-lines implementation; `MemberGraph.WithoutInternalTo` | — |

`IGraphStore` gains `UpsertCommunityReportsAsync` (Neo4j: Listing 12.6 with a `community_report_id` constraint and
a written-count check; PostgreSQL: Listing 12.7's `community_reports` table, no foreign key to `communities`, loaded
through Chapter 9's staging pattern). `EmbeddingInputs.ForReport` (Listing 12.8) builds the shortened embedding
input, and `VectorTarget.CommunityReports` maps to the `community_report_embedding` index (Neo4j) or the HNSW index
on `community_reports.embedding` (PostgreSQL, `vectors.sql`).

## Prerequisites

- Chapter 11's `cluster --seed 42 --out captures/run-a.json` as the last clustering run (it replaces the stored
  hierarchy), on the backend you choose. Check that the run printed a level 1.
- `reports`: Ollama with `atlas-qwen3-8k` and `Atlas__Llm__extraction__Digest` set (Chapter 4), and
  `nomic-embed-text` with `Atlas__Embedding__Digest` set (Chapter 10). The reports call runs on the keyed
  `extraction` client, so `num_ctx` 8192 and thinking off come from Chapter 4's options layer. A report decodes up
  to 1,500 tokens: recompute `Atlas:Llm:extraction:Timeout` with Section 4.4's rule and your Chapter 3 decode rate
  before the first full level. Chapter 4's cache is in memory, so every `dotnet run` starts cold.
- `check-citations` and `scan` need only the store.
- The context budget comes from Table 12.2: `Chapter12:TokenizerRatio` (1.3) and `Chapter12:TemplateTokens`
  (the 1,000-token stand-in) in this folder's `appsettings.json`. `reports` prints the template's own tiktoken
  count; replace both with your measured values (Exercise 2).

## Run it

The commands are the same in bash and PowerShell:

```bash
dotnet run --project chapters/Chapter12-Community-Reports -- reports --level 1
dotnet run --project chapters/Chapter12-Community-Reports -- check-citations --level 1
dotnet run --project chapters/Chapter12-Community-Reports -- scan --all-levels
```

- `reports --level L` takes every community at level L and every leaf above it (the level-0 roots that never
  split), adds their descendants, and generates finest level first. It prints the setup line and a summary (calls,
  failures, trimmed contexts, substitutions, suspect probe verdicts, the largest `OutputTokenCount` against the
  1,500-token reserve, quarantines, citation counts), embeds the stored reports' shortened form, and writes
  `captures/report-calls-level-L.jsonl` (one line per call: wall-clock time, `InputTokenCount`,
  `OutputTokenCount`, probe verdict, finish reason, trimmed, substitutions, outcome),
  `captures/citations-level-L.json` and, when anything failed twice, `captures/report-quarantine.jsonl`.
- `check-citations --level L` reloads the stored reports for that level, confirms every relationship and text-unit
  id they cite exists in the store, and prints the kept, unsupplied, entity-cited and dropped totals from the last
  `reports` run.
- `scan --all-levels` searches every stored report for the WIKI-0457 payload (read from the corpus's hidden block,
  never written into code) and lists findings that pair Northwind Telematics with carrier onboarding, each with its
  community and level. Read every hit against its citations.

Every count, time and pass rate describes your corpus, model and GPU only. Reports record `AclGroups` and `Flags`
and nothing enforces them yet (Chapter 20): treat a report whose `AclGroups` contains `fin-eng-restricted` as
restricted, and serve reports to operators only.

## Tests

`tests/Contoso.Atlas.Tests/Reports/ReportTests.cs` covers the prompt file and version, Table 12.2's budget, the
context's ranking, handles, row format, ordering stability, tag neutralization, trimming and S-row substitution,
`MemberGraph.WithoutInternalTo`, the citation resolver (R, S and E handles, unsupplied handles, dropped findings,
provenance once per member, access groups, flags, clamped impact, membership hash), the generator (leaves first,
substitution, one retry at ¾ budget then quarantine, cut-off and unparseable replies, a missing token count), the
quarantine file, the report statements for both stores, `ForReport`, and the lab's level plan and scan.
