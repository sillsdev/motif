# Read a Proposal's Parsimony status

`parsimony status` says what Parsimony found in a Proposal's latest Trial. A Trial runs the Grammar checks itself and compares its candidate with the Baseline, so nothing else has to be started.

The overall state is one of `not-set-up` (PanGloss is missing), `not-yet-run` (no completed Trial, a Trial of a chosen word list, or a comparison that is not available, with the reason), `ready`, or `stale` (the Baseline or PanGloss changed since the Trial). The Text group needs a saved Parsimony Selection and reports `not-set-up` until there is one.

Parsimony is advisory: a run that cannot finish never fails the Trial. There is no single score; each measure reports its own new, resolved, unchanged and changed-evidence findings. This command reads stored jobs and never starts a parse.

## Example

```powershell
motif parsimony status --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --proposal proposal/AbCd --json
```

## Freshness

A `ready` status was checked against the Baseline and PanGloss. An edit to the Proposal or to a human judgment since the Trial is not checked; run the Trial again after either. Above 10,000 entries the Trial checks nothing and the status says so.

## Related commands

- [Review grammar parsimony](cmd:parsimony) runs a measure or group by hand.
- [Show a Parsimony Report](cmd:parsimony%20show) reads a stored Report.
