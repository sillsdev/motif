# Apply pending changes

`motif apply --all-pending` applies all changes in the current pending Draft Proposal to the FieldWorks project in one unit of work. Motif records a Receipt when it writes changes.

## When to use it

Use this command after reviewing the pending Proposal and while FieldWorks has released the project. FieldWorks should reload the project after Motif reports a write.

A Proposal made only of the bounded Notebook judgment writes can be ready without a Correctness Assessment when its current bound Dry Run shows only Notebook record, owned-text and reserved-field effects. Mixed Proposals still need normal Readiness evidence. The Apply result records whether Correctness was exempt and why; Dry Run, Preflight and Apply still apply.

When Apply is refused with `apply.not-ready`, the current evidence does not satisfy Readiness. A timing-only Trial supplies no Correctness Assessment. A Correctness result with zero approved expectations supplies no comparison of approved readings. In a project with no stems, inspect the recorded parse results and comparisons. `--force` does not skip Readiness here; only [`motif apply --proposal <id> --force`](cmd:apply%20--proposal) does, and Autonomous mode refuses `--force` everywhere. A Trial names any grammar the parser dropped with only a warning, such as an environment it could not read. When that dropped grammar is in what the Proposal adds or edits, the Trial is not clean, and Apply is refused with `apply.dropped-grammar` until it is fixed, in the Proposal or in FieldWorks, and the Proposal is tried again. When the parser could not check for dropped grammar, or the Trial was made before the check existed, the Trial says so and is not clean; Apply is then refused with `apply.not-ready` until the Proposal is tried again.

## Example

```text
motif apply --all-pending --project <project> [--revision <r>] [--autonomous] [--message <text>] [--note] [--json]
```

## An agent does not apply a person's approvals

An agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) never stages an approval, so an approval in a Proposal is one a person staged and has not applied: a word's approval or disapproval, a Source occurrence approve or clear, a `MotifApprovals` write or a person's Answer. When the pending changes holds any, Apply run by an agent is refused with `apply.person-approvals-need-person` before the Trial or gate is read, and nothing is changed. The message names the Proposal and the operation kinds; ask the person to run `motif apply --proposal <id> --project <project>` without `--autonomous`. A Proposal with none, such as one the agent made, applies to an agent as above. A person at the CLI is never refused.

## Mode, message and note

Every Receipt records how the Proposal was applied, `person` or `autonomous`, and a message. With no marker the mode is `person`, and the message defaults to the Proposal's label; `--message <text>` replaces it (one line, at most 128 characters). An agent declares Autonomous mode with `--autonomous` or by setting `MOTIF_AUTONOMOUS=1` in its environment, and an autonomous Apply is refused with `apply.message-required` unless it gives a `--message`; combining Autonomous mode with `--force` is refused with `apply.autonomous-force`. The window always records `person`.

`--note` also writes one Notebook record of the "Motif change" type in the same unit of work as the changes: its title is the Proposal's label, and its text is the Rationale, the Receipt reference and the message. It is off by default. A later Proposal applied with `--note` writes its own note, and the earlier note remains.

## What it prints

The JSON response has `ok`, `applied`, `summary` and, when changes were applied, a `receipt` that carries the Readiness decision. Reload after `applied: true`. When the response carries `apply.reconciliation-needed`, a write may have happened or an earlier one was never confirmed. Reload, open Motif to check the project, and do not retry automatically. A no-op does not need a reload, and an uncertain change stays pending for review.

## Related commands

- [Read the project Overview](cmd:overview) reads stored evidence after you reload the project.
