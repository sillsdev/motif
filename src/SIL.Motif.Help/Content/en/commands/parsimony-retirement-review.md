# Read a retirement review

`parsimony retirement-review` reads the review state for one staged rule-based allomorph retirement Draft. It returns the latest Dry Run that matches the Draft and names the evidence that is not available yet. It never invents a finding or a parser result, and it changes nothing in the project.

## Example

```powershell
motif parsimony retirement-review <draft-id> --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it prints

The response names the Draft, the matching Dry Run when there is one, and each piece of evidence still missing. Parsimony is advisory: this review never decides whether a person may Apply.

## Related commands

- [Review grammar parsimony](cmd:parsimony) queues a selected measure.
- [Read a Parsimony Report](cmd:parsimony%20show) reads one stored Report by id.
