# Count hits and record the result

`P` is the anchored regex of the predicted forms for the rule, for example `^(stem1|stem2)(ending)$`. A control
`P_x` is the same regex with the changed letter replaced by control letter `x`.

Write the hits in held-out and the same words in discovery (absolute paths for `out`):

```
motif_query(from: "words", in: "corpus:held.tsv", where: 'form ~ "<P>"', out: "held-hits.txt", format: "words", select: "form", force: true)
motif_query(from: "words", in: "corpus:disc.tsv", where: 'form ~ "<P>"', out: "disc-hits.txt", format: "words", select: "form", force: true)
```

Rule hits are the words in `held-hits.txt` that are not in `disc-hits.txt`.

Repeat with each control regex `P_x`; the counts are `controls`. Add `at: "file:<p>.fwdata"`, `project: "<p>.fwdata"`
and `group_by: "parse.state"` to see which hits the grammar parses today.

Pass the numbers as the `result` of `motif_hypothesis_test(hypothesis_id: "<H-n>", project: "<p>.fwdata", result: {...})`
(camelCase fields):

```json
{"predicted": 24, "ruleHits": 31, "controls": {"l": 6, "n": 9, "g": 4, "t": 7, "h": 2},
 "margin": 22, "verdict": "PASS", "trialAttestedLosses": 0, "trialNewReadings": 3, "trialWorkSteps": 120,
 "command": "<the queries you ran>"}
```

`margin` is rule hits minus the best control; `verdict` is required (PASS, FAIL or UNDECIDED). The `motif_hypothesis_test` description lists every field and refusal.
