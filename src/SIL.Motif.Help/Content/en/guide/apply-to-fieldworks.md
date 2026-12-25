# Apply to FieldWorks

A person or an agent (`--autonomous`) can Apply. An agent needs a green Trial, declared expectations, and a cited Grammar Guide section; Proposals holding a person's approvals are refused with `apply.person-approvals-need-person`. Read the Proposal's changes, Rationale and evidence first ([Review a Proposal](guide:review-a-proposal)), back up the project in FieldWorks, because Motif does not back it up, and close the project in FieldWorks.

```powershell
motif apply --proposal <id> --project <fwdata>
motif apply --all-pending --project <fwdata>
```

[`apply --proposal`](cmd:apply%20--proposal) applies one Proposal. [`apply --all-pending`](cmd:apply%20--all-pending) applies your pending changes.

Every change must still fit, and the Proposal's Trial must be current and complete enough for the engine's readiness rules. A held FieldWorks project, lost approved analysis, dropped grammar or an unresolved previous Apply can prevent writing.

A successful Apply records a Receipt and makes the evidence of other open Proposals outdated, so measure them again before deciding. After an unconfirmed write, FieldWorks may already have these changes: check the project before trying again. Motif has no Undo for applied changes.
