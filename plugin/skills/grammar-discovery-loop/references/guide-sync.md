# Grammar Guide and sync

The Grammar Guide is the project's readable account of its grammar. Sections have stable section number identities;
Proposals explain changes. `motif_guide_check` shows where a section is out of sync with the grammar.

When a Proposal changes a grammar object, read the relevant Guide section and record the chosen mechanism,
evidence, decisions and uncertainty alongside the change. Consult [black-guidance.md](black-guidance.md),
[mechanism-ladder.md](mechanism-ladder.md).

**Outline (required).** File each decision under the object it changes, never under a hypothesis ID. Parts
(`#`), in order:

1. **Sounds and spelling** (always first). Under it:
   - letters and sounds;
   - natural classes;
   - sound rules, in the order they apply;
   - the required section **Spelling variants and non-standard forms** (below).
2. Word classes and inflection classes
3. Templates and slots
4. Derivation and extensions
5. Clitics
6. Irregular forms (stem names, exception features, variants)
7. Ad hoc rules
8. Records (measurement policy, sources, process)

Put the `Frame`, any overview, and policy sections after **Sounds and spelling** (policy and process notes go under
Records).

**Each sound rule must state:**

- what it does in plain words;
- one or two examples;
- its **source with a page**, linked through `guide source link` (only cite a page you have opened yourself), or the
  words **"our own analysis"** with the reason;
- how many real word pairs showed it, with the date and build.

**Spelling variants and non-standard forms (required, `##` under part 1).** Every Guide has it, even when it is empty
(say so). It records the calls a lane makes about attested words; FieldWorks holds the data and the section only
points at it. Its **How it works** states four things:

- *Accepted variants*: each parsed variant, and the mechanism: a variant entry with a Variant Type (Spelling Variant,
  Dialectal Variant, Free Variant), an allomorph, or a phonological rule when the variation is regular (swh: *muigizaji*
  with mu- before a vowel beside mw-: an allomorph or rule; *corona*/*korona*: a Spelling Variant entry).
- *Rejected non-standard forms*: each attested form the lane deliberately does not parse, with its standard form
  (swh: *nitakuitika* for *nitakuitikia*; *akakuwa*, *nikikuwa*). Each is a misspelling Disposition (`motif_wordform_dispose`, category `misspelling`, with the standard form as `intended`); a person may also have marked it SpellingStatus incorrect in FieldWorks.
- *Typos and disposition policy*: a typo of X is also a misspelling Disposition, with X as the intended form; what counts as a typo
  and when a word gets `motif_wordform_dispose` instead.
- *Dialect and register forms*: variant entries of type Dialectal or Free Variant, with the dialect or usage label.

The lists are computed, never pasted. **Grouping commands** holds two `motif-query` blocks. A Guide run line takes no
`--project` and no `--at`: the Guide reads the Baseline itself.

```motif-query
id: variants
title: Variant entries by Variant Type
run: motif query forms --where kind=variant --group variant-type --examples 1000
```

```motif-query
id: rejected
title: Wordforms marked incorrect
run: motif query wordforms --where spelling-status=incorrect
```

Ungrouped, the wordforms block lists every match (`--limit n` would keep only the first n; leave it out); `--examples` only sizes the example lists of a `--group` run.

The first groups variant entries by FieldWorks Variant Type (an allomorph is `kind=alternate`). A variant with several
types counts under each, one with none is `untyped`, and `--examples 1000` (the most allowed) lists every form of a type
up to that many; the group count is always exact. The second reads each wordform's **current** SpellingStatus from the
Baseline, so a mark made in FieldWorks counts. Its columns are `form`, `spelling-status` (correct, incorrect,
undecided), `intended-form` and `note` (where a mark made through Motif recorded them) and `tokens` (occurrences in the
Texts). `motif_decision_evidence(project: "<p>.fwdata", tier: "misspelled")` is a different thing: the history of marks made through Motif, paged
(follow `nextCursor`). A mark that was later cleared (a tier `undecided` row) or changed in FieldWorks still shows
there, and the older tiers `misspelled-typo` and `nonstandard-variant` are separate `tier` values. Use it to find who
marked a word and why, not to list the rejected forms. Record each call in the section's **Decisions** with `motif_guide_edit` (the Guide's own decide verb has no MCP tool yet).

Each section carries a paradigm or interlinear example. Forms quoted as ungrammatical or rejected belong under a **False parses** or **Does not parse** heading instead of **Examples**; the check expects those not to parse and reports `guide.example-now-parses` if they do. When a right and a wrong form stand side by side inside an **Examples** sentence, prefix the refused form with `*` (written `\*form` or `[*form]{.v}` in FieldWorks Markdown, so Markdig does not pair two `*` into italics) — it is tested as a negative example and reports `guide.example-now-parses` if it parses, not `guide.example-not-parsing`. Wrap a stored shape (underlying form) in slashes `/form/` (written `[/form/]{.v}`) to skip surface-word testing. A decision that changes the mechanism rewrites **How it
works** in the same Proposal; only **Decisions** keeps history. Process notes go under Records. An existing Guide restructures once, in one Guide-only Proposal, keeping GDR
numbers and moving process records under Records.

**Explicit exceptions.** Where the grammar represents something differently from the language, **Decisions** says so in
the five parts given under "Explicit exceptions" in [mechanism-ladder.md](mechanism-ladder.md).

A section has **How it works**, **Examples**, **Grouping commands**, **Exceptions**, **Decisions**, **Open questions**
and **In the grammar**, in that order. A part uses `#`, a section `##`, and template parts `###`. Generated
content is a view; the importer ignores its marked blocks. Use FieldWorks Markdown and preserve object links
and stable IDs. Do not turn a working guess into a decision.

**Grouping commands** holds ` ```motif-query ` definitions (`id`, `title`, one read-only `run: motif ...` command
without `--project`, optional `columns` and `sort`) and ` ```motif-show ` directives (`query: <id>`, optional `show:
table|counts|list`, `limit` and `columns`). Write a query with an existing read-only verb such as `run: motif query forms ...`. A `run:` line is stored text the Guide runs at render, not a call you make. Never paste a result into the section: results are computed at render
and are never stored. A directive must name a defined `id`. The Proposal's before and after rerun each query with
`as_of` set to the base revision and to the result revision (a project revision, not a grammar state). The exact syntax is in ADR 0005 D2.

Read a section with `motif_guide_show` and change it with `motif_guide_edit`, `motif_guide_add` or `motif_guide_move`;
there are no `gdr` aliases. `motif_guide_show` with no `id` lists the sections, `motif_guide_check` checks the Guide and `motif_guide_decide` records a decision. The Guide check reads the
captured project and existing Trial rows; it does not parse. Missing links, unverified examples and other
findings are advisory, including in the Trial review report. Include relevant words in a subsequent Trial when
there is no conclusive row. A warning does not block Finalize, Apply or Trial success.
