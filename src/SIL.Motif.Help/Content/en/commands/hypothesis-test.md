# Record a hypothesis test

`hypothesis test` records a rule-hypothesis-test result for a hypothesis from a control.json you fill from `query words` counts, or from a scorer `query` that Motif runs, with optional Trial numbers. A PASS needs 20 predicted forms and no attested loss.

## Example

```text
motif query words --in corpus:held.tsv --where 'form ~ "<predicted-forms regex>"' --out held-hits.txt --format words --select form --force
motif query words --in corpus:disc.tsv --where 'form ~ "<predicted-forms regex>"' --out disc-hits.txt --format words --select form --force
comm -23 <(sort held-hits.txt) <(sort disc-hits.txt) | wc -l
motif hypothesis test H-12 --project <fwdata> --file control.json --command "query words ..."
```

Count the rule's hits as the held-out matches that discovery lacks, then repeat with each control letter in place of the changed one. The file is a JSON object (`predicted`, `rule_hits`, `controls` as letter to hits, `margin`, `verdict`), with `trial_attested_losses` (required for a PASS, 0 when nothing attested was lost), and optionally `trial_new_readings`, `trial_work_steps` and `command`. A PASS is refused with fewer than 20 predicted forms, an attested Trial loss, no Trial losses recorded, no controls, fewer than 20 hits, or under twice the best control; record those as UNDECIDED or FAIL.

## Non-words from the hypothesis itself

`--non-words letter-swap[:N]` fills the counts for you. Motif takes the hypothesis's predicted forms, swaps the letters its change gains for other letters of the same class (the same swaps `workset build` makes), and counts, over the words of the saved project, how many predicted forms are attested and how many of the N non-words are attested anyway. N defaults to 100 and runs to 1,000; when more forms qualify than N, a seed fixed by the hypothesis id picks them, so one hypothesis gives one set. The test is recorded with `predicted`, `rule_hits`, the `letter-swap` control and the verdict, and the response carries `nonWords` with both rates. A high non-word rate flags overgeneration: the corpus cannot tell the rule's forms from noise.

```text
motif hypothesis test H-12 --project <fwdata> --non-words letter-swap:200
```

The counts would pass only with a Trial behind them, so give `--file` a document with `trial_attested_losses` (and optionally `trial_new_readings`, `trial_work_steps`, `command`); without it a passing count is recorded as UNDECIDED. With `--non-words` the file may not carry the verdict, counts, controls, `query` or `saved`.

## A document that runs the scorers

Scoring a hypothesised change on stems is a member of this document, not a flag of `query`. Give `query` a `motif.query.v2` document that may also carry `change`, `score`, `exceptions`, `context`, `unit`, `members` and `evidence`, or give `saved` the id of a saved Measure query (`P-msa-no-category`, `P-statement-unused`, `P-env-duplicate`, `P-feature-few-carriers`, `P-lexeme-near-duplicate`) in place of its `from`, `where` and `group`:

```json
{ "query": { "version": "motif.query.v2", "from": "stems",
    "change": { "dropped": "d", "gained": "r", "at": "final", "affixes": ["an", "un"], "wordSets": ["union"], "controls": 5 },
    "score": ["tolerance", "reliability", "control"] },
  "trial_attested_losses": 0 }
```

Motif runs the query over the stems the Trial read. A `control` score gives the verdict, `predicted`, `rule_hits`, `controls` and `margin`, and the test is recorded with them; the response also carries `scored` (the scores, and the evidence screen when `evidence` is true) and `notMeasured`. A query with no `control` score measures and records nothing: the response says `recorded: false`. A scorer member in a `query` run outside this document is refused, naming this command.

## Related commands

- [Check a change's neighbours](cmd:hypothesis%20neighbours) is the check that runs before any new object.
