# Autonomous workflow

Trigger this entry point when running as an Autonomous lane (`MOTIF_AUTONOMOUS=1` in the environment
or global `--autonomous` on the CLI). Autonomous mode is CLI-only (MCP has no Apply tool) and opts
in to agent rules: `--force` is refused, person-staged approvals cannot be applied, grammar edits
must cite a Grammar Guide section, and `apply --autonomous` requires a declared `[gate]` and
`--message`. See Help page `agents/start-here` for caller-role rules.

Every command takes `--project <p>.fwdata` (or positional `<p>.fwdata` where its usage says so).
Prefer `--json` and read stdout; never parse human text output.

## 1. Discovery

- **Surface and syntax.** Run `motif help --all --json` to enumerate available CLI commands,
  glossary terms, and Guide pages with full Markdown in `helpPage`. Inspect one verb with
  `motif help <verb> --full --json`.
- **Find the composer.** Run `motif find-composer --goal "<description>"` or
  `motif find-composer --subject <slug> --detail detailed` to get exact composer verbs and intent
  schemas. Do not guess a verb name or approximate a missing composer with unrelated edits.
- **Exact canonical IDs.** Use IDs returned by Motif. Run `motif id convert <id>` to convert between
  a FieldWorks GUID and a canonical ID. Inside intents, `lookup:<kind>:<name>` resolves an object
  by name against the target project (for example `lookup:category:Verb` or `lookup:phoneme:t`).
  Never infer identity from a similar name, form, or gloss.
- **Pagination.** List and query commands (`query words`, `query readings`, `grammar check`,
  `warnings`, `show`, `list requests`, `grammar progress --since`) return bounded pages with
  `nextCursor`. Repeat the same call with `--cursor <nextCursor>` until `nextCursor` is absent
  (set `--limit <1-200>` for an explicit page size), or pass `--out <file>` to write all rows
  with a receipt. Cursors are invalidated if the underlying words or arguments change.

## 2. Compose

- Start a Draft:
  `motif new --project <p>.fwdata --draft <name> --label "<reviewer-facing label>"`.
- Stage changes with `compose-*` verbs or one all-or-nothing batch file:
  `motif compose-batch --project <p>.fwdata --draft <name> --intents batch.json --guide <section-id> --validate`,
  fix any reported items, then re-run without `--validate`.
- Cite at least one Grammar Guide section on every grammar change (`--guide <section-id>[,<section-id>...]`,
  or per-step `"guides": [...]` inside a batch). Missing or unknown citations refuse with
  `guide.cite-required`.
- Chain newly created objects inside one batch with `"as": "<alias>"` and `"@<alias>"` (or typed
  selectors such as `@e:msa` and `@f:values:One`).
- Record rationale and Black justification before Trial/Apply:
  `motif proposal rationale <proposalId> --project <p>.fwdata --file rationale.md` and
  `motif proposal black <proposalId> --project <p>.fwdata --rung <n> --section <s> --tried <rung>:<why>`
  (or `--not-applicable <category> --reason <text>`).
- Revise by removing the old operation first (`motif remove-operations --project <p>.fwdata --draft <name> <operationId>`)
  and staging its replacement. Do not stack two edits on the same slot.

## 3. Revision-bound gate

- Confirm a declared gate exists in `<project>.motif.toml` beside the project:
  `motif config show --project <p>.fwdata --json` reports `gateWordSets`. Without `[gate] word-sets`
  and matching `[[review-word-set]]` tables, `apply --autonomous` refuses with `apply.gate-undeclared`
  and prints the TOML to add. The gate reuses `[gain-gate]` (`mode = "off" | "advisory" | "hold"`)
  and `[parsimony] block-on`. See `src/SIL.Motif.Help/Content/en/commands/config-show.md`.
- Run whole-grammar diagnostics against the Baseline (capture one first with
  `motif baseline capture --project <p>.fwdata` if missing):
  `motif grammar check --project <p>.fwdata --json` (pass `--stored-analyses budget|all|off` as needed).
  Check `shadowedAlternates`, `advisories`, and findings such as `grammar.template-has-no-slots`,
  `grammar.compound-nonhead-no-root`, `compose.compound-nonhead-stem-name`, and `grammar.blocked-allomorph`.
- Run the LibLCM-side Dry Run to bind the revision and inspect removed objects and warnings:
  `motif dry-run --project <p>.fwdata <proposalId> --json`.
- Proposals that need no Trial (for example Guide-only, Sources-only, text-note-only, or
  gloss-only edits — see `src/SIL.Motif.Help/Content/en/commands/apply-proposal.md`) skip step 4
  and still require `--message` on Apply.

## 4. Reviewed live Trial

- Run the Trial against the current Baseline and declared `[gate]`:
  `motif trial --project <p>.fwdata <proposalId> --json`.
  (It freezes the declared sets' source, membership, expectation, and policy digests.)
- Read the report:
  `motif proposal trial --project <p>.fwdata <proposalId>` (one-page decision view; `--json` adds
  `page` and summary counts). `Nothing needs you.` means `apply` would pass its checks now; inspect
  `gate.state` (`green`) and `gate.holds` for machine checks. No red flags means only "not bad",
  never "good".
- Export full lists without parsing text summaries:
  `motif proposal trial --project <p>.fwdata <proposalId> --out trial.jsonl --select report,rows`
  (or narrower `gained`, `lost`, `stopped`).
- Page reading-level changes and diagnose surprises:
  - `motif query readings --project <p>.fwdata --in trial:<jobId> --at trial:<jobId> --vs baseline --where "change has lost"`
  - `motif explain --word <word> --project <p>.fwdata --at <proposalId> --vs baseline`
- If every hold is linguistically intended, declare it on the **Trial** (not on `apply`) with
  `motif proposal trial --project <p>.fwdata <proposalId> --refresh-report` and the matching TSV or
  reason flag: `--expect-loss`, `--expect-open`, `--expect-gold-doubled`, `--expect-lost-reading`,
  `--expect-capped`, `--expect-work "<reason>"`, or `--expect-split-listed "<reason>"`. Export
  starter TSV templates with `--select open`, `--select doubled`, or `--select lost-readings`.
  Empty reasons keep holding the gate. A negative-set word that newly parses or a lowercase form
  that stopped parsing cannot be waived here.

## 5. Apply (`--autonomous`)

- Apply only when the newest gating Trial matches the current Proposal revision, Baseline, build,
  and declared `[gate]` digest:
  `motif apply --proposal <proposalId> --project <p>.fwdata --autonomous --message "<one line, <=128 chars>"`.
- Optional flags: `--note` (writes a "Motif change" Notebook record), `--lock-wait-timeout-ms <ms>`,
  `--input-tokens <n>`, `--output-tokens <n>`, `--effects`.
- Rules and expected refusals:
  - `--force` is refused (`apply.autonomous-force`).
  - `--expect-*` flags are refused on `apply`; they belong on the Trial report (`proposal trial --refresh-report`).
  - Missing `--message` refuses with `apply.message-required`.
  - Missing `[gate]` refuses with `apply.gate-undeclared`; stale, incomplete, or held gate refuses with `apply.trial-gate`.
  - Unlisted removals refuse with `apply.precondition-failed` (`unlisted-removal`); re-run `dry-run` so they are reviewed under `motif/removedObjects`.
  - Person-staged approvals refuse with `apply.person-approvals-need-person`; leave those for a person.
  - Uncited agent grammar changes refuse with `apply.agent-changes-uncited`; restage with `--guide`.
- Record the Receipt's `declaredSets.digest` and compare it against the Trial report you reviewed.

## 6. Live reconciliation

- Check live project state (locks, external changes, cache health, pending undo count):
  `motif status --project <p>.fwdata --json`.
- Verify the applied Receipt and composer provenance:
  `motif show <proposalId> --project <p>.fwdata --json` and
  `motif proposals --project <p>.fwdata --applied --json`.
- If Apply returned `apply.reconciliation-needed`:
  - When it says the change was saved but not recorded, re-run
    `motif apply --proposal <proposalId> --project <p>.fwdata --autonomous --message "<summary>"` so
    Motif writes the Receipt from the matching applied-log entry.
  - Otherwise inspect the live project, then run `motif baseline capture --project <p>.fwdata` so
    later Trials compare against the true live state.
- Check grammar progress and inventory/coverage deltas:
  `motif grammar progress --project <p>.fwdata --since <proposalId> --json` (and `--delta` for
  comparable movement). If `coverageNotice` appeared, run the one whole-corpus `motif assess`
  command it prints so subsequent Trials continue the coverage chain.

## Diagnosis and authoring recipes

Cross-skill links stay backticked rather than Markdown links so each skill folder remains
self-contained. Read these before guessing at a repair:

- **Symptom routing (missing, wrong, ambiguous, slow):** `plugin/skills/fieldworks-parsing-expert/references/diagnosis.md`
- **Loader drops and silent omissions:** `plugin/skills/fieldworks-parsing-expert/references/loader-traps.md`
- **Correctness gotcha corpus (15 topics):** `plugin/skills/fieldworks-parsing-expert/references/broken/index.md`
- **Performance gotcha corpus (10 topics):** `plugin/skills/fieldworks-parsing-expert/references/speed/index.md`
- **Bounded experiments and oracle matrix:** `plugin/skills/fieldworks-parsing-expert/references/workflow/measuring.md`
- **Affix classification and template finality:** `plugin/skills/fieldworks-parsing-expert/references/workflow/affix-status-and-spurious-parses.md`
- **Optional slots, zero affixes, and multiple templates:** `plugin/skills/fieldworks-parsing-expert/references/workflow/optional-slots-null-affixes-multiple-templates.md`
- **Ordered rule and exception blocks:** `plugin/skills/fieldworks-parsing-expert/references/workflow/ordered-rule-exception-blocks.md`
- **Inflection classes and MPR features:** `plugin/skills/fieldworks-parsing-expert/references/workflow/inflection-classes-and-mpr-features.md`
- **Circumfixes and discontinuous morphemes:** `plugin/skills/fieldworks-parsing-expert/references/workflow/circumfixes-and-discontinuous-morphemes.md`
- **Motif encoding guides** (`motif help guide:encoding/<topic> --full`): `workflow`, `mechanism-ladder`,
  `conditioned-allomorphs`, `stem-names`, `feature-conditioned-slots`, `feature-rules`,
  `phonological-rules`, `suffix-prefix-slots`.
- **Command details:** `src/SIL.Motif.Help/Content/en/commands/compose-author-affix-template.md`,
  `src/SIL.Motif.Help/Content/en/commands/grammar-check.md`,
  `src/SIL.Motif.Help/Content/en/commands/proposal-trial.md`,
  `src/SIL.Motif.Help/Content/en/commands/grammar-progress.md`.

## Known grammar traps (synthetic checks)

Use small invented positive and near-negative forms to verify each trap in a Trial before trusting a
fix. Examples below are synthetic placeholders, not real language data.

| Trap | Failure mode | Synthetic check | Reference |
|---|---|---|---|
| **Optional-only Final templates** | An all-optional non-final template (`final: false`) satisfies its obligation by skipping every slot, defeating "must be followed by more derivation". In a final template (`final: true`), independent optional slots license unwanted half-combinations as well as bare stems. | List all 4 cells for two slots (`stem`, `stem-a`, `b-stem`, `b-stem-a`) and verify only permitted cells parse. Give a non-final template at least one obligatory slot. | `plugin/skills/fieldworks-parsing-expert/references/broken/single-template-independent-slots-illegal-combos.md`, `plugin/skills/fieldworks-parsing-expert/references/workflow/affix-status-and-spurious-parses.md` |
| **Stem name on a bare stem** | A stem-name region tests the word's *current* feature bundle for explicit membership, not mere compatibility (absence of a conflicting value). A bare stem—or one whose template affixes never supply the tested feature—fails the match. | Pair stem `kat` (tagged `snA`, region `pers=1`) with default untagged `kt`: test bare `kt` (must parse), bare `kat` (must not take `snA`), and `kat-a` where `-a` supplies `pers=1`. | `plugin/skills/fieldworks-parsing-expert/references/broken/stem-name-explicit-feature-requirement.md`, `plugin/skills/fieldworks-parsing-expert/references/broken/stem-name-affix-requirement-trace-misreading.md` |
| **`^0` vs `0`** | `^0` (along with `*0`, `&0`, `∅`) is a parser-reserved null-affix spelling meaning zero realization; `0` is an ordinary literal character. A zero affix is still a real rule subject to slot, category, feature, and environment checks—it is not a fallback default in an obligatory slot. | Author null marker `^0` (never as a phoneme; `compose-author-phoneme` refuses reserved markers). Test the zero cell, an overt cell (`stem-a`), and an illegal omission where the zero rule's condition fails. | `plugin/skills/fieldworks-parsing-expert/references/broken/null-affix-cannot-express-default.md` |
| **Ordered conditioned allomorphs** | An earlier form blocks every later form of the same entry wherever its environment matches (the lexeme form is always last). Adjacent forms with identical environment sets free-fluctuate, except multi-environment affix forms break adjacency (and left-context order matters). | Put narrowest first (`-ta` after `[C]`, `-a` elsewhere). Test a consonant-final stem (`pak-ta`, not `pak-a`) and a vowel-final stem (`pa-a`); reversing order shadows `-ta` (`grammar.blocked-allomorph`). | `src/SIL.Motif.Help/Content/en/guide/encoding/conditioned-allomorphs.md` |
| **Compound head vs bound member features** | HermitCrab keeps a compound split only when the non-head is a bare root allomorph (no affixes/interfixes on the non-head), tests a non-head's stem name against the *whole* compound word's features (including the head's inflection), and caps compound rules at one application by default (`maxApps` overrides endocentric only; exocentric ignores it). | Test a 2-part compound (`rootA-rootB`), a 3-part compound (`rootA-rootB-rootC`), and a compound with an inflected head (`rootA-rootB-a`) when `rootA` carries a stem name. Check `grammar.compound-nonhead-no-root` and `compose.compound-nonhead-stem-name`. | `plugin/skills/fieldworks-parsing-expert/references/broken/compounding-max-application-count-default.md` |
| **One clitic boundary** | By default (`notOnClitics: true`), phonological rules run on the word *before* any clitic attaches, so a rule will not fire across the clitic boundary. Setting `notOnClitics: false` with `compose-set-not-on-clitics` runs rules on the word with its clitic attached. | Compare a stem-plus-affix word (`pak-a`) against a stem-plus-clitic word (`pak=a`): confirm the rule fires on `pak=a` only when `notOnClitics` is `false`. | `src/SIL.Motif.Help/Content/en/commands/compose-set-not-on-clitics.md` |
