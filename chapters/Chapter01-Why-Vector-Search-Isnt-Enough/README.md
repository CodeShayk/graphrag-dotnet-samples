# Chapter 1 — Why Vector Search Isn't Enough: Meet GraphRAG

The lab counts the documents in atlas-corpus v1.0 by type, by format and by ACL group, so you can compare the
totals with Table 1.1 and record how the handoff notes divide between Markdown and plain text.

## Prerequisites

- .NET 10 SDK. Nothing else: the lab reads files only, with no model, Ollama, Neo4j or PostgreSQL.

## Run it

From the repository root:

```bash
dotnet run --project chapters/Chapter01-Why-Vector-Search-Isnt-Enough -- inventory
```

Options: `--corpus <folder>` points at another corpus folder (default `corpus/atlas-corpus-v1.0`, resolved
against the repository root). `--help` lists the commands.

The command prints the total, the counts by type, format and ACL group, the postmortem split by format with
the number from 2025, and the handoff-note split between Markdown and plain text. It exits with code 1 if a
document is missing from `acl.json` or a file isn't a recognized corpus document.

## What to expect

The book's Table 1.1 describes the full corpus: 312 documents, 5 in `fin-eng-restricted`, postmortems split
40 Markdown and 8 PDF. The repository ships a 52-document sample (`corpus/README.md`), so the totals you see here
are smaller: 52 documents, 5 restricted, 24 postmortems (22 Markdown, 2 PDF, 22 from 2025) and 6 handoff notes
(3 Markdown, 3 plain text). The five restricted documents are the same as in the full corpus.

After the inventory, copy the seven rows of Table 1.2 into a file, add your two prediction columns and commit it.
Chapter 21 compares them with what the finished system does.

## Files

- `Program.cs` — the `inventory` command.
- `CorpusInventory.cs` — the counting logic (also compiled into `tests/Contoso.Atlas.Tests`).
- `captures/` — save your inventory output here if you want to keep it.
