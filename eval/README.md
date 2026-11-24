# Evaluation inputs (Chapter 18)

- `questions@v1.json`: the frozen question set, 40 questions: Local 10 (Q3, Q6), MultiHop 8 (Q1), Global 8 (Q2, Q7),
  Temporal 6 (Q4), Refusal 4, Permission 4 (Q5). The signature questions keep the ids `q1` to `q7`. Expected evidence is
  keyed by document and section and was written from the corpus and its metadata, never from community reports.
  Permission questions are asked as `eng-all` alone; every other question by an operator holding both groups.
  Freeze the file before you look at results: any edit bumps it to `questions@v2.json`, and results from two versions
  are never compared.
- `judge-labels/`: labelled judgments for measuring the judge's agreement (Cohen's kappa for pairwise verdicts,
  weighted kappa for groundedness grades). See its README.
- `runs/` (git-ignored): one folder per evaluation run (`eval-r1`, `eval-r2`, …) with `run.json`, the answers,
  judgments, groundedness scores and edge checks. Answers asked in the operator scope quote restricted documents, so
  keep this folder under the same controls as Chapter 13's response cache.
