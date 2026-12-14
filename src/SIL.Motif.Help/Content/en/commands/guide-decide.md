# Record a judgement call in a Grammar Guide section

`guide decide --project <fwdata> <section-id> --choosing <A> --over <B> --because <reason> [--draft <name>]` stages one judgement call under the section's **Decisions** heading, written the way the Guide template asks:

```text
- A or B, I am choosing A, because the reason.
```

The heading `### Decisions` is added at the end of the section when it has none, and a later call is added to the same list. To check a call without staging it, add `--dry-run` to the single form: it reads the text exactly as staging does and prints the entry that would be stored. Each part is one line and none may be blank; a part is written as text, so `*`, `_`, `[` and backslash are escaped (a raw `<` is escaped for you), and a reason that already ends in a full stop keeps it. The verb records a call; the grammar lead or linguist makes it (ADR 0004). Like `guide edit`, it stages into the pending changes, or into the named existing `--draft`, and a Guide-only Proposal is exempt from the Autonomous Trial gate.

```text
motif guide decide --project Koro.fwdata GDR-4 --choosing "plural -ng" --over "plural -ngo" --because "-ngo only appears after vowels in the Gospel of Mark"
```

When the pending changes (or the named `--draft`) change objects of the project and the section links none of them, the decision is still staged, with a warning: the text output says `warning: section number links none of the N object(s) this Proposal changes` and names up to ten of them by canonical id and operation kind, and the JSON result carries `unlinkedProposalObjects` (each with `id` and `operationKinds`) and `unlinkedProposalObjectCount`. It is a hint that the decision may be under the wrong section; link the objects from the section with `guide edit`, or file the decision under a section that links them. Other Guide-section edits and text Notes in the Proposal are not counted, and a section that links any one of the objects gets no warning. A link to an allomorph's entry or to an inflection class's category counts as linking the allomorph or class, because those are the objects FieldWorks opens for them.

The generated `motif_guide_decide` MCP tool takes `id`, `choosing`, `over`, `because`, `project` and an optional `draft`; it records one call per call (the `--from` batch is CLI only). Like every MCP write it runs as an agent, so the same check that guards `compose` refuses an approval, and a decision is only text in the Guide. A value flag left without a value is refused. The section must be in the Baseline or added earlier in the same Draft with `guide add` (a first Guide is one Proposal), and the project's styles must include Heading 3 and Bulleted List, which a FieldWorks project has.

Any section takes a decision by its section number, including the required section "Spelling variants and non-standard forms" under Orthography and segments, where the call about each deliberately unparsed attested form is recorded:

```text
motif guide decide --project Koro.fwdata GDR-3 --choosing "nitakuitika is incorrect" --over "nitakuitika parses" --because "a non-standard form of nitakuitikia"
```

## Record many decisions at once

`guide decide --project <fwdata> --from <file.jsonl | -> [--dry-run] [--draft <name>]` stages a batch, so a lane records its decisions with one command and no script. The file holds one JSON object per line, with the string keys `section`, `choosing`, `over` and `because`, optionally `rung` and `tried`, and no others. The Guide template has no field for a rung or for what was tried, so `tried` takes the place of `over` (or, when `over` is also given, is added to it as `(tried: X)`) and `rung` is added to the end of `because` as `(rung: X)`; blank lines are skipped:

```text
{"section":"GDR-4","choosing":"plural -ng","over":"plural -ngo","because":"-ngo only appears after vowels"}
{"section":"GDR-7","choosing":"prefix ka-","over":"prefix ki-","because":"ka- is the Mark 1 form"}
```

Each row gets the same warning for its own section, in the text output under its line and in its row's `unlinkedProposalObjects` and `unlinkedProposalObjectCount`. Each row is written as the single form is, and rows for one section are added to its Decisions list in file order. Every row is read the way the Guide reads it before anything is staged, so a bad row refuses the whole batch with `guide.decisions-invalid`, names its line in the message and in the `row` fact, and stages nothing. A bare `@` or `<` that opens nothing (`a @ b`, `mail@host`, `a<b`) is plain text. A tag (`<NP>`), an autolink or raw HTML is not refused: the one Markdown rule escapes the `<` as `\<` before the text is read, so it is stored as the literal text you typed and the printed entry shows the escaped form (the same rule applies to a Rationale, a Comment, `guide edit` and a finalize). A citation (`@smith`), an inline reference (`@{`), or a `*`, `_`, `[` or backtick that the Guide cannot read as Markdown is refused before anything is staged, as `guide.decision-invalid` (batch: `guide.decisions-invalid`) naming the field and character offset; write `\@`, `\*`, `\_`, `\[` or `` \` `` to keep it as text. `--dry-run` runs that check, prints each line's entry and stages nothing; run the same command without it to stage. A section that does not exist, or a Draft that does not, refuses the batch the same way. The whole batch is then staged in one Draft save, into the pending changes or the named existing `--draft`, so a failure at that step also leaves nothing staged.


Text that breaks a `refuse` wording rule is refused as `guide.wording`, with every hit (the matched text, the rule, the reason and the wording to use instead) in the facts and nothing staged; a `warn` rule only adds a warning to the answer. `guide check --wording` runs the same check over an existing Guide.
