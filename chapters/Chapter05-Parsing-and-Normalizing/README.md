# Chapter 5 — Parsing and Normalizing the Corpus

The lab parses every document in the corpus into Atlas's normalized document model (`Document` → `Section` →
`Block`) with one parser per format, assigns ids, ACL groups and content hashes in `DocumentBuilder`, flags
duplicate wiki pages, and prints (and with `--report` writes) the parse report. The parsers live in
`src/Contoso.Atlas.Core/Parsing`:

| File | What it does | Listing |
|---|---|---|
| `DocumentModel.cs` | `Document`, `Section`, `Block` (with `Page`, `Hidden`, `LastPage`), `ParseResult`, `IDocumentParser` | 5.1 |
| `DocumentBuilder.cs` | `DOC-` id, ACL group from `acl.json` (fails closed), SHA-256 over normalized text after `norm-v1` | 5.2 |
| `MarkdownParser.cs`, `FrontMatter.cs`, `AdrStatus.cs` | Markdig walk, YAML front matter (YamlDotNet), the ADR status table and status line | 5.3, 5.4 |
| `WordParser.cs` | Headings by outline level, style chain, style name; tables as `header=value` rows (vMerge, gridSpan) | 5.5, 5.6 |
| `WikiHtmlParser.cs` | AngleSharp; boilerplate selectors; hidden text kept as `Hidden = true` with an `html.hidden-text` finding | 5.7 |
| `NearDuplicates.cs` | Word shingles and Jaccard | 5.8 |
| `PdfParser.cs` | PdfPig words, Docstrum blocks, reading order; repeated margins dropped; headings by font size; tables rebuilt across page breaks with `Page`/`LastPage` | 5.9, 5.10 |
| `TextDecoder.cs`, `TextNormalizer.cs` | Strict UTF-8 then Windows-1252; line endings, NFC, ligatures, PDF-only hyphen rejoining | 5.11, 5.12 |
| `PlainTextParser.cs`, `SourceDates.cs`, `TableRows.cs` | Plain-text handoff notes, source dates (never file timestamps), the shared row format | — |
| `CorpusParser.cs` | Parses a corpus folder, reconciles parsed + failed against files read, marks `duplicateOf`, the parse report | 5.7 |

## Prerequisites

.NET 10 SDK only. No Ollama, Neo4j or PostgreSQL.

## Run it

From the repository root (bash and PowerShell alike):

```bash
dotnet run --project chapters/Chapter05-Parsing-and-Normalizing -- parse --corpus corpus/atlas-corpus-v1.0 --report
dotnet test tests/Contoso.Atlas.Tests --filter "FullyQualifiedName~GoldenParseTests"
```

The command prints per-format totals, the reconciliation line, the `fin-eng-restricted` documents, warnings by
code, hidden-text findings, duplicate pairs and the `date.missing` list, and with `--report` writes the JSON report
(setup line first) to `captures/parse-report.json`. It exits non-zero when parsed + failed doesn't equal the files
read.

**Sample counts.** The repository's corpus is a 52-document sample of the 312-document atlas-corpus v1.0 (see
`corpus/README.md`), so the reconciliation line accounts for 52 documents, not 312, and the duplicate check flags
one copied wiki page (WIKI-0298, a copy of WIKI-0205), not nine: 51 documents go on to Chapter 6, not 303. The other
checks in Section 5.7 hold as printed: exactly five documents carry `fin-eng-restricted`, WIKI-0457 has one
hidden-text finding, and no document has `acl.missing` or `pdf.scanned-page`.

## Golden tests

`tests/Contoso.Atlas.Tests/Parsing/GoldenParseTests.cs` (Listing 5.13) pins the RefundWorker dependency row, the
Fabrikam SLA table (against `Golden/CTR-FABRIKAM-2024.sla.txt`, rebuilt across the page break, so `LastPage > Page`)
and ADR-0051's status line and date. `ParsingTests.cs` covers the decoder, normalizer, status table, builder, each
parser and the corpus run.

The golden file holds restricted (fictional) contract terms; see the chapter's Security note before copying this
pattern to a real corpus.
