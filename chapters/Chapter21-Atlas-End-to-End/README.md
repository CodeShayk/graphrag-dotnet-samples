# Chapter 21 — Atlas End to End: The Seven Questions Revisited

The lab runs the seven signature questions through the finished, routed service on atlas-corpus v1.1, under the test
user who asks each one, beside a vector baseline rebuilt on the same corpus, and checks each answer against Table
21.1. It is the last step of Listing 21.1, which first applies v1.1 to the hardened run and gates it.

`SevenLab.cs` posts each question to `POST /api/ask` (Q1 and Q6 as `tomas`, Q2 as `grace` and as `samir`, Q3 as `leah`,
Q4 and Q7 as `grace`, Q5 as `samir` and as `priya`) and the same question to `POST /api/ask/vector` as an operator. It
prints the route, the answer, the resolved citations and the citation-gate counters beside the baseline answer, then
the checks from Table 21.1's last column: the route, the documents the citations should resolve to, Samir's permission
decline, a canary scan of each answer and, for Q6, that Northwind Telematics never appears.

## Prerequisites

- atlas-index-r3, Chapter 20's hardened run, published; the services and models from Chapter 19.
- The API started with the baseline rebuilt on v1.1: set `Atlas__Baseline__CorpusPath=corpus/atlas-corpus-v1.1` in the
  AppHost's terminal before `dotnet run --project src/Contoso.Atlas.AppHost` (the AppHost passes its environment on).
- atlas-index-r4 in its own store (Chapter 20): on PostgreSQL `CREATE DATABASE atlas_r4 TEMPLATE atlas_r3;` and the
  update pointed at `atlas_r4`; on Neo4j a container named in `Atlas:Storage:Neo4j:RunUris:atlas-index-r4`.
- Outside `Atlas:Serving:BatchWindow` (19:00-07:00) the update and the harness wait; set
  `Atlas__Serving__BatchWindow=always` to run them now.

## Run it (Listing 21.1)

```bash
dotnet run --project chapters/Chapter13-Orchestrating-Indexing -- update --corpus corpus/atlas-corpus-v1.1 --previous atlas-index-r3
dotnet run --project chapters/Chapter20-Security-and-Governance -- gate --run atlas-index-r4 --previous atlas-index-r3
dotnet run --project chapters/Chapter21-Atlas-End-to-End -- seven --run atlas-index-r4
dotnet run --project chapters/Chapter18-Evaluation -- answer --questions eval/questions@v1.json --configs "vector,routed" --seeds "42,7,11" --run eval-r2
dotnet run --project chapters/Chapter18-Evaluation -- judge --run eval-r2
dotnet run --project chapters/Chapter18-Evaluation -- report --run eval-r2
```

In PowerShell, keep the quotes around the comma-separated lists. If the gate fails, stop: the previous run keeps
serving. Restart the API after the gate publishes atlas-index-r4, so it reads the new store; its answer cache is
cleared on the first question after the publish either way. `seven` warns when the published run isn't the one you
name. For the harness, set `Atlas__Baseline__CorpusPath=corpus/atlas-corpus-v1.1` in that terminal too, so its vector
configuration reads v1.1, and point its storage at atlas-index-r4's store.

The lab posts to `Chapter21__ApiUrl` (default `http://localhost:5280`) and writes `captures/seven-<run>.json`. Nothing
here was captured for the book: your run fills Table 21.1, with the setup line and the scope sentence.
