# Read a Parsimony Report

`parsimony show` reads a previously stored Parsimony Report by id. It reads the saved Report and does not invoke PanGloss.

## Example

```powershell
motif parsimony show --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" <reportId> --json
```

The response returns the Report id, its frozen Baseline and artifact identities, its Assessment references, findings, and rendered text.
A Report over the 8 KB read budget is cut to its header, run counts and the first findings that fit; `findingsTotal` and `findingsOmitted` count them and `nextStep` names the commands that read the rest. Pass `--out <file>` (`--force` replaces it) to write the whole Report to a file; the answer is then its header and receipt. `parsimony --wait` cuts its Report the same way.
A check that could not look appears as a note: an information line in the rendered text and in `notes`, never a finding. A Report also lists authored grammar settings the parser ignores, as information only.

## Related commands

- [Review grammar parsimony](cmd:parsimony) creates a Parsimony Report.
