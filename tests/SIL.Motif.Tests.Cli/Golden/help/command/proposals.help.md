# List Proposals

`proposals` lists every Proposal in a project, grouped by what to do with it, with what each one changes and the numbers its latest [Trial](term:trial) measured beside today's.

## When to use it

Use it to see what is waiting for review, what needs another try, and which changes are your own and not yet applied. The Proposals page in the window reads the same list.

## Example

```powershell
motif proposals --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
motif proposals --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --include-set-aside --json
motif proposals --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --status rejected --json
motif proposals --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --applied --composer compose-author-phoneme --json
```

## What it prints

Each Proposal carries its label, status and group: **WaitingForYou** (a complete Trial matches the project and the Proposal as they are now), **NeedsAnotherTry** (the project or the Proposal moved since the Trial, or its latest Trial is running or did not finish), **NotTried** (no Trial exists), **NotAppliedYet** (your own collected changes) or **SetAside** (closed: applied, rejected, superseded or withdrawn). Closed Proposals are counted in `setAsideCount` and listed only with `--include-set-aside`. `--status <status>` lists only the Proposals in one stored status, open or closed: `draft`, `proposed`, `deferred`, `applied`, `rejected`, `superseded` or `withdrawn`; any other value is refused with `proposal.unknown-status`. A deferred Proposal is still open and is grouped by its Trial like a proposed one.

`--applied` lists only applied Proposals, and each card carries `appliedComposers`: one row per composer that made changes, with the `changeIds` it recorded and the `objectIds` it changed. `--composer <verb>` (which implies `--applied`) lists only the Proposals that verb made changes in, with only that verb's row. It takes the verb a person typed: a `compose-*` verb, or `import` for a record import. A verb no applied Proposal used returns an empty list; a name that is no composer verb is refused with `proposal.unknown-composer`, which lists the valid names. `--composer unknown` lists Proposals whose changes no verb is recorded for: every Proposal applied before composers were kept, and pending-change edits, which have no single verb. `--applied` and `--composer` do not go with `--status` other than `applied`. In the MCP tool `motif_proposals` they are `applied` and `composer`.

`--label <label>` (MCP `label`) lists only the Proposals carrying that Backlog label; a label no Proposal carries lists none. Each card carries its `labels` and its own `links` when it has any, put there by `proposal label add` and `proposal link`.

A stored Proposal or Draft whose content cannot be read is left out of the list and named in `unreadable`, with its id, its label when it has one, its draft name when it is a Draft, and why. Motif does not change or delete it. The window says how many could not be read and names them.

A Proposal also lists its change kinds, such as two rules, one allomorph and one approved parse, and the ids of other Proposals that change one of the same words. Its Trial summary pairs five numbers, each as a value before and after: Text Coverage, approved words kept, approved words, parse time on this computer and the warning count. The Trial's parser work, in parser work against the Baseline, is reported beside them, and that is the figure to compare. The window shows it as **Work**, blank when the Trial cannot be compared with today's parse, and adds the time on this computer last. A Trial over only the touched words still pairs the totals: every word it did not measure keeps today's value. Chips count approved words the Trial lost and changes that no longer fit.

## Trying a Proposal again

In the window, **Try again** on a card measures the Proposal on a copy of the project. The copy is thrown away and your FieldWorks project is not changed. A card whose Trial is still running says **Trying…** and offers no second button.

## Output size

`proposals` returns the Proposals that fit the 8 KB read budget, at least one, in text and in JSON; `total`, `nextCursor` and `nextStep` say which page this is, and text ends with "N more Proposals" and the command that reads them. A script that reads every Proposal must follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page. `--out <file>` writes every Proposal to that file as JSON (`--force` replaces one) and adds an `out` receipt with `path`, `format`, `rows` and `sha256`. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.

## Related commands

- [Read the project Overview](cmd:overview) reads one Proposal's Trial with `--proposal`.
- [Delete a closed Proposal](cmd:delete%20--proposal) removes a closed Proposal that never applied.

An agent (MCP, or the CLI with `--autonomous`) may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`), the `motif-out` folder of the system temp folder or the project's trial-exports folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. An existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`). A person at the CLI may write anywhere.
