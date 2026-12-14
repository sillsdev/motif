# Reaffirm ambiguity patterns a Proposal leaves stale

`guide reaffirm --project <fwdata> --reason "<one line>" [--section <section-id>] [--draft <name>]` stages one `guide/pattern/reaffirm` operation per pattern it covers. Each rewrites the pattern's `stamp` and `morphemes` lines to the Draft's after-state and adds one `reaffirmed: <time> <by> | <reason>` line, so a reader in FieldWorks sees who vouched for it and why. Nothing is deleted and the forms never change.

- **When.** Apply is refused as `apply.stale-links` while a Proposal would leave a pattern stale, dangling or unreadable that the project does not hold so now, or touches one already stale (it changes that section's claim text or an analysis the pattern names), for example one that edits the How it works, Exceptions or Decisions text of the section that explains a pattern, or the features or gloss of a morpheme it names. The refusal counts the patterns per section and names this command with a `--reason` to fill in; a Proposal that leaves only dangling or unreadable patterns is refused as `apply.dangling-links`, whose next step is `guide pattern retire`. A named Proposal's reaffirm goes to its reopened Draft (`--draft <name>`). Stage it into the same Draft after the edit, finalize, dry-run and apply again.
- **Scope.** Without `--section`: the patterns this Draft makes stale. With `--section`: every stale pattern of that section, including staleness that came from outside Motif (a FieldWorks edit, Send/Receive); the same command, run through its own Proposal, clears it. The project is never reaffirmed as a whole.
- **Reason.** Required, one line of at most 200 characters (`guide-pattern.reason-required`). The next Trial report counts the reaffirmations and shows each reason.
- **Who.** An agent or a person may. An agent's call needs each section it covers to exist (`guide.cite-required`) and may reaffirm only patterns an agent staged itself (`guide-pattern.not-yours`); a person's pattern is reaffirmed over the CLI. Apply is CLI-only, so an agent's reaffirm reaches the project only through a CLI Apply (a person's, or an autonomous one that passes its gate).
- **Not for real changes.** If what a pattern covers changed, retire it (`guide pattern retire`) and stage a new one (`guide pattern add`). A dangling or unreadable pattern cannot be reaffirmed: a restamp does not repair a link. With nothing stale in scope the call is refused as `guide-pattern.nothing-stale`.

```text
motif guide reaffirm --reason "Wording change only; the -ttt/-tt+-t split still holds" --project Koro.fwdata
motif guide reaffirm --section GDR-12 --reason "Reread after Send/Receive; still correct" --project Koro.fwdata
```
