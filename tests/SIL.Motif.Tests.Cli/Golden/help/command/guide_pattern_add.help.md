# Stage an ambiguity pattern

`guide pattern add --project <fwdata> <GDR-n> <form> <form> [<form>...] [--pos <id>] [--infl-class <id>] [--slot <id>] [--draft <name>]` stages one operation that makes an ambiguity pattern under the Guide section that explains it. The pattern is an item named `Ambiguity: ...` whose Discussion opens with a `motif-pattern` block (who, class, when, the narrowing, the stamp of the section's claim parts and the stamp of the linked analyses, each `c1:<hex>`), and each concurrent form is a child item whose Discussion is one line of `silfw://` links to the analyses in surface order. FieldWorks stores and shows them; a pattern approves no word.

- Each `<form>` is the canonical ids of its analyses joined by `+`, such as `<msa-1>+<msa-2>`, or `entry/msa` tokens, with spaces between morphs. Give at least two forms that differ. The alternative that is only the shared morphs is the form `(none)`, at most one. A morph that is in every form is refused: write what differs. Read the ids with `query msas`.
- `--pos`, `--infl-class` and `--slot` narrow the pattern to a category, an inflection class or an affix slot, each a canonical id of that kind. There are no wildcards on the differing morphemes.
- The section is the call's citation: an agent that names none that resolves is refused as `guide.cite-required`. The section is read as the Draft will leave the project.
- Only this verb and `guide pattern retire` change these items; every other write refuses them. The forms never change after staging. People may view, edit and delete them in FieldWorks, and a hand edit that breaks a line or the name makes the pattern `unreadable`.
- Apply, then `baseline capture`; `query guide --select id,pattern-count,+patterns` reads them with each pattern's state: `ok`, `stale` (the section's How it works, Exceptions or Decisions text, or a linked analysis's category, class, slots, features or gloss, changed since the pattern was stated: it keeps its loss protection and loses its waiver and coverage credit), `dangling` (a link does not resolve, or resolves to the wrong class) `retired`, or `unreadable` (a malformed block or line, a block with no stamp line, a name that lost its `Ambiguity: ` prefix, or fewer than two forms). `+patterns` pages by pattern: a row ends with an `omitted` count and a `next` command when more remain.

```text
motif guide pattern add GDR-12 "<msa-a>+<msa-b>" "<msa-c>" --pos <pos-id> --project Koro.fwdata
```
