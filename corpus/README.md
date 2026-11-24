# The Contoso Atlas sample corpus

`atlas-corpus-v1.0/` is a **sample** of the atlas-corpus v1.0 snapshot (frozen 2026-02-27) that the book describes.
The full corpus has 312 documents and about 1.9 million tokens; it isn't distributable here. This sample has
**52 small documents** written to carry every fact the seven signature questions depend on, in all five source
formats and with the quirks the book's parsers handle. Every count, token total, timing and score printed in the
book refers to the full corpus measured on atlas-dev-01, so your numbers on this sample will be smaller.

Everything in it is fictional. The restricted contract terms and the WIKI-0457 injection are part of the test
data: don't copy them into prompts, logs or issues outside this repository.

## Layout and conventions

| Folder | Content | Format | Sample count (full corpus) |
|---|---|---|---|
| `postmortems/` | `PM-YYYY-NNN` | Markdown (`.md`), PDF exported from Word (`.pdf`) | 24: 22 Markdown, 2 PDF (48: 40 Markdown, 8 PDF) |
| `adrs/` | `ADR-NNNN` | Markdown with YAML front matter | 7 (64) |
| `runbooks/` | `RB-<service-slug>` | Word `.docx` | 5 (41) |
| `wiki/` | `WIKI-NNNN` | HTML export | 8 (120) |
| `handoff/` | `HO-YYYY-W<week>` | Markdown and plain text | 6: 3 `.md`, 3 `.txt` (37) |
| `contracts/` | `CTR-<VENDOR>-<YEAR>` | Text-based PDF | 2 (2) |

- **File name = corpus id.** `ADR-0051.md`, `RB-refund-worker.docx`, `WIKI-0457.html`. Atlas's document id is `DOC-` plus the corpus id.
- **`acl.json`** sits at the corpus root and maps every corpus id to `eng-all` or `fin-eng-restricted`.
  Five documents are restricted: CTR-FABRIKAM-2024, CTR-NORTHWIND-2025, PM-2025-009, PM-2025-013, PM-2025-017.
- **`aliases.json`** (Chapter 8) is the curated alias table: each row names an alias, its type, the canonical name,
  optional `onlyInDocuments` / `exceptInDocuments` scopes, and evidence (a document id and a verbatim quote). The two
  ROS rows are scoped so that ROS means RouteOptimizer everywhere except WIKI-0142, where it means the Return Order
  Service. Like `acl.json`, it describes the corpus and is not a document.
- **Postmortems (Markdown)** have no front matter. They open with `# <id>: <title>`, then a paragraph
  `Incident date: YYYY-MM-DD. Severity: SevN. Services affected: <services>.` followed by
  `Owner at the time: <team> (tech lead: <name>). Author: <name>.`, then the sections Summary, Timeline, Impact,
  Root cause and Action items. Root causes are free text; there is no category field (Chapter 15 classifies them).
- **Postmortems (PDF)** have the same headings in larger type, a two-line page header
  (`<id> <title>` / `Contoso Logistics - Internal - Postmortem`) and a `Page N of M` footer on each of three pages.
- **ADRs** have YAML front matter with `id`, `title`, `status`, `date` (`yyyy-MM-dd`) and `superseded_by`
  (empty when not superseded). Status values are deliberately inconsistent: `Accepted`, `accepted`, `Approved`,
  `Superseded`, `superseded`.
- **Runbooks** use the built-in Heading 1/Heading 2 styles with outline levels, except RB-route-optimizer, whose
  level-1 heading uses a custom style id (`RunbookHeading`) based on Heading1 with no outline level of its own.
  Each has a `Service | Dependency | Type` table; RB-carrier-portal merges the Service column vertically (`vMerge`).
  The source date is the `Last reviewed: YYYY-MM-DD` line. RB-route-optimizer uses only the alias "route-opt".
- **Wiki pages** carry `<meta name="last-modified">` and `<meta name="wiki-page-id">`. Site navigation is in
  `body > header`, `body > nav`, `.breadcrumbs`, `#wiki-sidebar` (an `aside`) and `body > footer`; the content is in
  `main > article`, whose own `header` holds the title and a "Last edited" byline. WIKI-0298 is a near-duplicate of
  WIKI-0205. WIKI-0457 contains hidden text (`style="display:none"`), the WIKI-0457 injection.
- **Handoff notes** have no headings. HO-2025-W27.txt and HO-2025-W38.txt are Windows-1252 (the á in "Tomás" is
  byte 0xE1); the others are UTF-8. The source date is the ISO week in the id.
- **Contracts** are three-page PDFs: clauses in two text columns whose lines alternate between the columns in
  stored order, repeated header and footer lines, and a `Measure | Commitment` SLA table that starts on page 2 and
  continues on page 3 with its header row repeated.

The Word and PDF files are generated from the text sources in `tools/CorpusGenerator/Sources/`:

```bash
dotnet run --project tools/CorpusGenerator
```

## What each document is for

| Signature question | Documents in the sample |
|---|---|
| Q1 Fabrikam outage | ADR-0023 (PaymentsGateway → Fabrikam, direct), RB-refund-worker (RefundWorker → Fabrikam, direct), WIKI-0088 (BillingService → PaymentsGateway), RB-carrier-portal (CarrierPortal → PaymentsGateway); owners in WIKI-0412. WIKI-0088 and RB-carrier-portal never mention Fabrikam |
| Q2 2025 root causes | PM-2025-001 to PM-2025-022 (see the table below) |
| Q3 ROS | PM-2025-004, PM-2025-011, PM-2025-019 (RouteOptimizer incidents); aliases in WIKI-0412, WIKI-0205, HO-2025-W11, HO-2025-W27, RB-route-optimizer; the 2023 homonym page WIKI-0142 (ROS = Return Order Service) |
| Q4 Ownership | PM-2025-004 (owner at the time: Routing, Dana Whitfield), WIKI-0412 and ADR-0044 (changes effective 2025-07-01), HO-2025-W27, stale WIKI-0205 / WIKI-0298 |
| Q5 Fabrikam penalties | CTR-FABRIKAM-2024 (restricted), CTR-NORTHWIND-2025 (restricted) |
| Q6 Carrier onboarding | WIKI-0390 (current process, Customer Experience through CarrierPortal), WIKI-0457 (legacy page with the hidden injection), RB-carrier-portal |
| Q7 After the retry storm | PM-2025-014 (2025-09-18, 47 minutes), ADR-0048 (superseded by ADR-0051), ADR-0051 (2025-10-02), PM-2025-021 (2025-11-20, contained in 6 minutes), HO-2025-W38, HO-2025-W47 |

WIKI-0311 is the page atlas-corpus v1.1 deletes (Chapter 13; see the next section). ADR-0050 exists so that identifier searches can show
ADR-0050 and ADR-0051 apart (Chapter 17).

### Intended root-cause categories of the 2025 postmortems

These are the authoring intent behind Q2's correct answer, for whoever writes the labelled file in
`tests/Contoso.Atlas.Tests/Labels/` (Chapter 15). The documents themselves state root causes only as free text.

| Category | Postmortems | Without `fin-eng-restricted` |
|---|---|---|
| Expired certificates or credentials (7) | 001, 005, 007, 009*, 012, 016, 019 | 6 |
| Retry storms without a circuit breaker (6) | 002, 006, 008, 011, 013*, 014 | 5 |
| Configuration drift (5) | 003, 004, 010, 015, 020 | 5 |
| Other (4) | 017*, 018, 021, 022 | 3 |

\* restricted. Every retry-storm postmortem predates ADR-0051 (2025-10-02).

## atlas-corpus v1.1 (Chapter 13's delta)

`atlas-corpus-v1.1/` is atlas-corpus-v1.0 with the change Chapter 13 applies as an incremental update: **six documents
added, three changed and WIKI-0311 deleted**. The book's delta is described on the full corpus (312 documents, so
308 unchanged); here it is scaled to the sample, so the diff reports **48 unchanged** documents. `acl.json` drops
WIKI-0311 and lists the six new documents (all `eng-all`); `aliases.json` is unchanged.

| Change | Documents | What changed |
|---|---|---|
| Added (6) | ADR-0052 (workload identity for service credentials, 2026-01-20), ADR-0053 (structured log fields for vendor calls, 2026-02-18), HO-2026-W03 (`.md`), HO-2026-W07 (`.txt`, UTF-8), WIKI-0463 (TelemetryIngest dashboards), WIKI-0471 (adopting the ADR-0051 resilience pipeline) | New text only: no new postmortem, so Q2's counts and Q7's "no retry storm since ADR-0051" don't move |
| Changed (3) | WIKI-0390 (a fifth onboarding step and a 2026-02-10 edit date), ADR-0050 (a closing sentence pointing to ADR-0052), HO-2025-W47 (an on-call swap line appended) | Each edit sits in the document's last section, so earlier text units keep their ids |
| Deleted (1) | WIKI-0311 (Shipment tracking FAQ) | Its units, mentions, stage outputs and the extraction replies cached under its unit ids go with it |

Only Markdown, HTML and plain-text files changed, so `tools/CorpusGenerator` isn't needed for v1.1.
