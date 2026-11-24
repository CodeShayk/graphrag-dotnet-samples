# Judge labels

This folder ships **without labels**. Labelled judgments have to be produced by people who read the answers, and the
book's owner has yet to decide how many and how (Chapter 18). Until files exist here, the report prints the judge's
kappa as "n/a (no labels)".

The judge command reads two optional JSON-lines files (lines starting with `//` are comments):

- `pairwise.jsonl`, one labelled verdict per line, in one slot order:
  `{"question": "...", "criterion": "Comprehensiveness", "answer1": "...", "answer2": "...", "label": "1"}`
  (`label` is `1`, `2` or `tie`). Agreement is reported as Cohen's kappa.
- `groundedness.jsonl`, one graded answer per line:
  `{"question": "...", "answer": "...", "context": "...", "label": 4}` (`label` 1 to 5). Agreement is reported as
  linearly weighted kappa, so a near miss counts less than a far one.

State at the top of each file, as a `//` comment, how many labels it holds and how they were produced. Fix the kappa
threshold (`Atlas:Evaluation:KappaThreshold`) before the run; below it the report withholds win rates and still prints
the kappa. Labels quote answers, so they may contain restricted text: keep them under operator permissions.
