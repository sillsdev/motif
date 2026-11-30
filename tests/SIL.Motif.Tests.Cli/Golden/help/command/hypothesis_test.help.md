# Record a hypothesis test

`hypothesis test` records a rule-hypothesis-test result for a hypothesis from a control.json you fill from `query corpus forms` counts, with optional Trial numbers. A PASS needs 20 predicted forms and no attested loss.

## Example

```text
motif query --corpus held.tsv forms where 'form ~ "<predicted-forms regex>"' --write-words held-hits.txt --force
motif query --corpus disc.tsv forms where 'form ~ "<predicted-forms regex>"' --write-words disc-hits.txt --force
comm -23 <(sort held-hits.txt) <(sort disc-hits.txt) | wc -l
motif hypothesis test H-12 --project <fwdata> --file control.json --command "query corpus forms ..."
```

Count the rule's hits as the held-out matches that discovery lacks, then repeat with each control letter in place of the changed one. The file is a JSON object (`predicted`, `rule_hits`, `controls` as letter to hits, `margin`, `verdict`), with `trial_attested_losses` (required for a PASS, 0 when nothing attested was lost), and optionally `trial_new_readings`, `trial_work_steps` and `command`. A PASS is refused with fewer than 20 predicted forms, an attested Trial loss, no Trial losses recorded, no controls, fewer than 20 hits, or under twice the best control; record those as UNDECIDED or FAIL.

## Related commands

- [Check a change's neighbours](cmd:hypothesis%20neighbours) is the check that runs before any new object.
