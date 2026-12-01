# Withdraw a Proposal

`motif withdraw --proposal <id>` takes back an open Proposal and marks it withdrawn. The Proposal and its Trials stay in the project's closed list; the changes are not applied.

## When to use it

Use it when an author no longer wants an open Proposal to go forward. Motif finalizes a Draft before withdrawing it, so its content remains available if someone reopens it. This command does not withdraw your own pending changes; take those out in **Proposals**, under **Your Changes Not Applied Yet**, instead.

Assistants need Advanced AI mode to use the MCP tool. Turn it on in **Settings** under **Assistant Access**, or run `motif settings advanced-ai on`. In a sandbox, set `MOTIF_ADVANCED_AI_MODE_PATH` to a writable preference file.

## Example

```text
motif withdraw --proposal <id> --project <project> --json
```

## What it prints

The Proposal's id and new status, `withdrawn`. A person can reopen a withdrawn Proposal as a Draft under the same id, with its history kept.

## Related commands

- [List Proposals](cmd:proposals) shows withdrawn Proposals with `--include-set-aside`.
- `motif reopen --proposal` opens a withdrawn Proposal as a Draft.
- [Delete a closed Proposal](cmd:delete%20--proposal) removes a withdrawn Proposal that never applied.
