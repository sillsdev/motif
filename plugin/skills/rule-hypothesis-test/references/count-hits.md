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

Write these numbers in the hypothesis record:

- predicted forms and rule hits
- each control letter's hits
- margin and verdict (PASS, FAIL or UNDECIDED)
- Trial attested losses, new readings and work steps
- the queries you ran

`margin` is rule hits minus the best control.
