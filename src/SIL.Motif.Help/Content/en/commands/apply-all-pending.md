# Apply pending changes

`motif apply --all-pending` applies all changes in the current pending Draft Proposal to the FieldWorks project in one unit of work. Motif records a Receipt when it writes changes.

## When to use it

Use this command after reviewing the pending Proposal and while FieldWorks has released the project. FieldWorks should reload the project after Motif reports a write. A project saved by an older FieldWorks is refused with `project.unloadable` and left untouched: open it once in FieldWorks, then apply again.

A Proposal made only of the bounded Notebook judgment writes can be ready without a Correctness Assessment when its current bound Dry Run shows only Notebook record, owned-text and reserved-field effects. Mixed Proposals still need normal Readiness evidence. The Apply result records whether Correctness was exempt and why; Dry Run, Preflight and Apply still apply.

When Apply is refused with `apply.not-ready`, the current evidence does not satisfy Readiness. A Correctness result with zero approved expectations supplies no comparison of approved readings. In a project with no stems, inspect the recorded parse results and comparisons. `--force` does not skip Readiness here; only [`motif apply --proposal <id> --force`](cmd:apply%20--proposal) does, and Autonomous mode refuses `--force` everywhere. A Trial names any grammar the parser dropped with only a warning, such as an environment it could not read. When that dropped grammar is in what the Proposal adds or edits, the Trial is not clean, and Apply is refused with `apply.dropped-grammar` until it is fixed, in the Proposal or in FieldWorks, and the Proposal is tried again. When the parser could not check for dropped grammar, or the Trial was made before the check existed, the Trial says so and is not clean; Apply is then refused with `apply.not-ready` until the Proposal is tried again.

## Example

```text
motif apply --all-pending --project <project> [--revision <r>] [--autonomous] [--message <text>] [--note] [--lock-wait-timeout-ms <ms>] [--no-background] [--effects] [--input-tokens <n>] [--output-tokens <n>] [--json]
```

## An agent does not apply a person's approvals

An agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) never stages an approval, so an approval in a Proposal is one a person staged and has not applied: a word's approval or disapproval, a Source occurrence approve or clear, a `MotifApprovals` write or a person's Answer. When the pending changes holds any, Apply run by an agent is refused with `apply.person-approvals-need-person` before the Trial or gate is read, and nothing is changed. The message names the Proposal and the operation kinds; ask the person to run `motif apply --proposal <id> --project <project>` without `--autonomous`. A Proposal with none, such as one the agent made, applies to an agent as above. A person at the CLI is never refused.

An agent's Apply is also refused, with `apply.agent-changes-uncited`, when the Proposal holds a grammar change an agent staged without citing a Grammar Guide section; nothing is applied. Restage it with `--guide <section-id>`, or ask the person to apply it.

## Mode, message and note

Autonomous Apply requires a gate declared in `<project>.motif.toml`. Without one it refuses with `apply.gate-undeclared` and prints the exact TOML to add. Declare your gold word list as a named review set and list its id in `[gate] word-sets`; [project settings](cmd:config%20show) shows the format. The gate reuses the existing `[gain-gate]` policy and `[parsimony] block-on` list.

The newest Trial must have measured the required sets under the current declaration and have a saved `green` gate. When the parser cannot be located or launched, `apply.trial-gate` names `parser-unavailable`, the paths probed and why each failed; set `MOTIF_PANGLOSS_EXE` or put `pangloss` beside `motif`. Motif checks the loaded live project's semantic state and writing-system files under the Apply lease before writing. A changed project, word-set source or policy, missing or historical evidence, a failed or pending newest Trial, incomplete evidence, an unexpected loss, or a new second reading held for review is refused with `apply.trial-gate`. Motif does not fall back to an older green Trial. Capture a fresh Baseline after an external save, then start a fresh Trial. Inspect its named losses, stopped words and held words. Supply `--expect-loss <file>` only for intended losses when starting that Trial; it does not excuse incomplete measurement or a second-reading hold.

Every Receipt records how the Proposal was applied, `person` or `autonomous`, and a message. With no marker the mode is `person`, and the message defaults to the Proposal's label; `--message <text>` replaces it (one line, at most 128 characters). The message is stored in the project, in Motif's record of the Apply; [`project publish`](cmd:project%20publish) cuts it from the copy it writes. An agent declares Autonomous mode with `--autonomous` or by setting `MOTIF_AUTONOMOUS=1` in its environment, and an autonomous Apply is refused with `apply.message-required` unless it gives a `--message`; combining Autonomous mode with `--force` is refused with `apply.autonomous-force`.

`--lock-wait-timeout-ms <ms>` waits up to that long for another Apply on the same project to finish, then takes the project lock. Without it, or when the wait runs out, Apply refuses with `apply.in-progress` and exit code 3, naming the process that holds the project; repeat the command later. Exit code 0 means the changes were applied, so a script needs no check of the output text.

`--note` also writes one Notebook record of the "Motif change" type in the same unit of work as the changes: its title is the Proposal's label, and its text is the Rationale, the Receipt reference and the message. It is off by default. A later Proposal applied with `--note` writes its own note, and the earlier note remains.

## What it prints

Text output summarizes operation counts by kind, observed effects and warnings, then gives the path to the complete effects list under the project's worker-root `artifacts/effects` folder. Add `--effects` to print the list in the terminal. The JSON response has `ok`, `applied`, `summary` and, when changes were applied, a `receipt` that carries the Readiness decision and full `effects` array, with an `effectsSummary` alongside it. Reload after `applied: true`. When the response carries `apply.reconciliation-needed`, a write may have happened or an earlier one was never confirmed. Reload, open Motif to check the project, and do not retry automatically. A no-op does not need a reload, and an uncertain change stays pending for review.

`--input-tokens <n>` and `--output-tokens <n>` record the model tokens spent on the Proposal in its progress event, which [grammar progress](cmd:grammar%20progress) reads with `--since`. A number below 0 or above a million million is left out of the event and never refuses the command.

## Related commands

- [Read the project Overview](cmd:overview) reads stored evidence after you reload the project.

Apply does not report before/after project hashes. Its save check verifies the applied-log entry; the effect digest identifies the effects list.

The summary shows at most ten warnings, each limited to 240 characters, with total and omitted counts. Complete warnings remain in the effects list. Effects files expire after seven days; a per-project 64 MiB budget may remove files older than one day sooner.
