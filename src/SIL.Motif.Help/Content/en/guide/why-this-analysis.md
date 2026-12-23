# Why This Analysis?

[`explain`](cmd:explain) says why the parser did what it did for a word, in the Baseline or after a Proposal.

```powershell
motif explain --word <word> --project <fwdata>
motif explain --word <word> --expect <morphs> --project <fwdata>
```

It reports the recorded analyses with their morphemes, the rules on the best path, where each failed path stopped, and parser work in steps. `--show` selects paths, steps or forms, and `--out` writes everything.

A search that stopped at its work limit or time safety net reports **at least** the failed paths it recorded. An incomplete or missing trace never means that there were none, and a missing count is not zero.

A **Tried** rule was not necessarily applied, and **Blocked** names a recorded event without naming an unrecorded blocker. A reason PanGloss did not record is shown as not recorded.

A trace can contain real project data; review it before sharing.
