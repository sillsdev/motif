# Count hits and write control.json

`P` is the anchored regex of the predicted forms for the rule, for example `^(stem1|stem2)(ending)$`. A control
`P_x` is the same regex with the changed letter replaced by control letter `x`.

```bash
# hits in held-out, and the same words in discovery (MCP: motif_query_corpus_forms with write_words and force)
motif query --corpus held.tsv forms where 'form ~ "<P>"' --write-words held-hits.txt --force
motif query --corpus disc.tsv forms where 'form ~ "<P>"' --write-words disc-hits.txt --force
comm -23 <(sort held-hits.txt) <(sort disc-hits.txt) | wc -l     # rule hits
```

Repeat with each control regex `P_x`; the counts are `controls`. Add `--at file:<p>.fwdata --project <p>.fwdata`
and `--group-by parse.state` to see which hits the grammar parses today.

```json
{"predicted": 24, "rule_hits": 31, "controls": {"l": 6, "n": 9, "g": 4, "t": 7, "h": 2},
 "margin": 22, "verdict": "PASS", "trial_attested_losses": 0, "trial_new_readings": 3, "trial_work_steps": 120}
```

`margin` is rule hits minus the best control; `verdict` is required (PASS, FAIL or UNDECIDED). `motif help
hypothesis test --full` lists every field and refusal.
