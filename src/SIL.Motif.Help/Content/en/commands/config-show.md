# Show project settings

`config show` reads the named Assessment scopes and related settings stored beside one FieldWorks project.

## When to use it

Use it before measuring when you want to confirm which Assessor, Assessment kinds, or resource limits a named scope selects. A scope provides context for an Assessment; it does not gate whether two measurements can be compared. The Default Selection's parsing limits are saved separately; use [selection show](cmd:selection%20show) to read them.

## Example

```powershell
motif config show --project "C:\FieldWorks\Projects\Koro\Koro.fwdata"
```

## What it prints

The command prints the saved project settings, or their structured form when `--json` is supplied. It reads configuration and does not run PanGloss.

## Refuse a guess spelled like a listed stem

With this setting on, PanGloss does not guess an unknown root that is spelled like a stem the lexicon already lists, so a wrong form of a known word is not taken for a name. A word left with no other reading then has none. The match is case-sensitive: with only `lumi` listed, a guess `Lumi` is not refused, so a name spelled like a common word but capitalised still gets through. FieldWorks itself does not refuse these guesses, so its own parser can show readings that Motif does not.

```toml
[parser]
refuse-listed-stem-guesses = true
```

It is off by default. A person turns it on or off by editing `<project>.motif.toml`; no Motif command writes it, Motif never writes it into the FieldWorks project, and agents never edit it. `config show` reports it. It has no effect when the project's root guessing is off.

Every parse Motif starts uses it, and answers saved with one value are never used with the other: after a change the words are parsed again, and a Trial made before the change does not stand for an Apply after it. While it is on, an Affected Set is the whole word list, because no screen applies the setting, and `why-not` runs without it and says so. When a guess is refused, `query words` (`+parse`) and `check` show the refused guessed stem form(s) (`refusedListedStemGuesses`), and `trace` includes the full `refusedListedStemGuesses` record with the matched listed stem.

## Set a parser work limit for the project

A word that needs more parser work than the limit stops, and a Trial reports it as capped, so the gate cannot measure it. A word that
the parser's search stopped at its compound depth is reported apart, as `compound-depth`: no limit changes it. Turn off
deriving before compounding or inflecting before compounding, or narrow the compounding rule (either changes the grammar for all words), or declare the stop
with `--expect-capped`. A word that the parser's quick check rejects before the search has no analysis. To give every parse the same higher limit, add this project setting:

```toml
[parser]
work-limit = 60000000
```

The value is a positive whole number or `unbounded`. Trial, Assess and the Trial an Apply runs all use it. The order is the same everywhere: an explicit `--parser-work-limit` flag, then the limit a saved Default Selection or the scope itself carries, then the project's `[parser] work-limit`, then the default of 20,000,000 work units. A Selection or scope limit equal to the default of 20,000,000 counts as unset, because a Selection saved without a limit stores the default; the project's `[parser] work-limit` then applies. A Selection limit that differs from the default always beats the project setting, so a Selection cannot pin exactly 20,000,000 against a project limit. An invalid setting is refused with `config.invalid` on Trial and Assess as well as on explain. `explain` passes the limit to PanGloss as `--work-cap`: the frozen limit of the Trial it explains when there is one, otherwise the limit a Trial would freeze now, and it says which. A value that is not a positive whole number or `unbounded` is refused with `config.invalid`, naming the line. `config show --json` reports it as `parserWorkLimit`, and a Trial and its evidence export report the limit that measured their words.

A Trial measures once more every word its first pass left unfinished, because the work limit or the time safety net stopped it, on the side where it stopped (a word that finished on one side is not parsed again there), and only a word still unfinished after that counts as unmeasured. The pass has two steps on each side. First `pangloss screen` (the plain screen, on exactly the grammar that side measured) answers yes, no or undecided for those words; only its sound "no" settles a word, as no parse (a loss if the word parsed in the Baseline). "Yes", "undecided" and a "no" that only says the character table cannot segment the word settle nothing, and a screen that fails (refused build, killed, timed out, unreadable rows) settles nothing and says why in `secondPass.screen.failed`. Then each word still unfinished is parsed again under the limit below. The second pass runs under `[parser] second-pass-work-limit`, which takes the same values as `work-limit` and defaults to 10 times the first pass's work limit. A value that is not higher than the first pass's work limit runs no second pass. The pass always has a time net, also under `unbounded`: the estimate from the parse rate, else 10 times the first pass's net, else one hour. A time limit set in the Selection holds in both passes instead, so a word it stopped is not parsed again. The Trial's evidence export receipt reports the pass as `secondPass`: every re-parsed form with the work it needed on each side and whether that side re-parsed, the words and seconds the pass took, `screen` (words sent, settled as no parse, yes, undecided, seconds, `failed`), `reparsed` and `reparseSettled` (how many word sides the re-parse measured and how many it finished), a `beforeScreened`/`afterScreened` flag on each form, `failed` when the re-parse gave nothing, and `skipped` (`explicit-limits`) when the caller supplied the Trial's limits so no second pass ran. `config show --json` reports the setting as `secondPassWorkLimit` when the project declares one.

`query affected` and a Trial's Affected Set share one time budget over the slot wait, both screens and the read of their rows. `[parser] affected-budget-ms` sets it in milliseconds (a whole number from 1 to 86400000, 24 hours; there is no unlimited value) and `query affected --budget-ms` outranks it; with neither it is 30 minutes. When it runs out the set is the whole corpus, labelled `screen-unavailable:budget` or `screen-unavailable:budget-slots`. Under `--scope auto` (the default) the screens also get at most half the estimated parse time; see [Trial](cmd:trial).

## The corpus is a Source

A project's corpus is its Sources of kind corpus or word-list, registered with [source add](cmd:source%20add). Every verb that takes `--corpus` reads them when you leave the flag out and says `corpus: <path> (from Sources: <ids>)`; `--corpus source:<id>` reads one. A `[corpus]` table in `<project>.motif.toml` is refused, and the refusal names `motif source add`.

## Declare an Autonomous Apply gate

Add this to `<project>.motif.toml`, beside the project, to require the saved Selection named Gold words:

```toml
[gate]
word-sets = ["gold"]

[[review-word-set]]
id = "gold"
name = "Gold words"
role = "regression"
selection = "Gold words"
```

Save that Selection before running a Trial. To use a review word-set JSONL manifest instead, replace `selection` with `manifest = "gold.jsonl"`; relative paths resolve beside the TOML file. The list must be nonempty and name distinct declared review sets. An absent `[gate]` refuses Autonomous Apply with `apply.gate-undeclared`; it does not imply a default gate. `config show --json` reports the required ids as `gateWordSets` when declared and omits that field otherwise.

A set's `role` is `regression` or `reference` for gold words or `negative` for known non-words; `motif query readings --in trial:<jobId>` shows each against the delta.

The Trial freezes their source, membership, expectation and policy digests. Autonomous Apply requires complete measurement and the current declaration; changing a Selection, manifest or policy requires a fresh Trial.

A word the Baseline's phoneme inventory cannot segment counts as measured with no Reading, so a project's first
sound system can be applied; the report still counts it. A word only the Proposal's inventory rejects stays
unmeasured, because that can hide a loss. A capitalised word rejected as written also needs its lowercase form
measured on both sides. If that form stops parsing it is a lost word, which `--expect-loss` naming either spelling
excuses on a new Trial; in a negative set a lost parse is what the set wants. A lowercase form that was not measured
holds the gate and no declared loss excuses it. A declared set whose
every word, lowercase forms included, is rejected on both sides proves nothing and is not green: add a word the new
phoneme inventory can segment, or take the set out of `[gate]`, then run a fresh Trial.

A word in a declared `negative` set, or its lowercase form, that had no Reading before and has one after holds the
gate in every project, whether or not the project has a whole-word assertion for it. Fix the grammar, or take a word
that is in fact valid out of the negative set, then run a fresh Trial. No declared expectation excuses it. A word that
already had a Reading before, as written or in lowercase, is already accepted and does not hold the gate.

The gate reuses these existing settings:

```toml
[gain-gate]
mode = "advisory"
min-attested-per-object = 1.5

[parsimony]
block-on = []
```

Gain modes are `off`, `advisory` (default) and `hold`. `hold` keeps a declared gate from being green below the threshold. Added phonological rules and affix processes are exempt. Parsimony blocks only opted-in measures: `R-word-disapproved-produced` and `R-word-negative-accepted`. Missing required measurement remains unmeasured. A person's Apply keeps its existing Readiness checks.

```toml
[alerts]
doubled-slop = 0.01
```

`doubled-slop` is the share, from 0 to 1, of the words that parsed before a change that may gain a second Reading before the Trial raises `newly-doubled` Alerts. The default is 0.01; 0 raises on any.

## Let an agent remove unknown-author changes

An agent removes pending changes an agent staged. A change a person staged, or an unknown-author change (a pending change whose author Motif cannot tell), needs a person, so `remove-pending-change` and `remove-operations` refuse it with `agent.human-only`. To let an agent remove unknown-author changes, a person adds this project setting:

```toml
[agents]
may-remove-unknown-author = true
```

It is off by default and covers only unknown-author changes; a change a person staged is still refused. An agent never edits the `[agents]` section; only a person does, by editing `<project>.motif.toml` (project copy and store restore carry the file but never switch it on). Each time an agent uses it, the Proposal's Conversation gets a Motif-written note naming the setting, its value and the removed change or operation ids. A change staged before authorship was recorded counts as having no recorded author. `config show --json` reports it as `mayRemoveUnknownAuthor`. See [remove-pending-change](cmd:remove-pending-change).

## Related commands

- [Measure a Selection](cmd:assess) uses the configured scope when one is named.
- [Show the Default Selection](cmd:selection%20show) reads the project's usual word list.
- [Set Selection limits](cmd:selection%20set-limits) changes its parser work limit or time policy.
