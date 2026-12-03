# Decide an analysis

```sh
motif compose-edit-analysis-decision --project language.fwdata --draft <name> \
  --intent '{"decision":"approve","analysis":"<analysisId>"}'
```

The closed intent records one human decision. For `approve`, `disapprove` or `unknown`, name the stored analysis by its exact canonical identity in `analysis`; `unknown` removes an earlier approval or disapproval and is refused when the analysis has none. For `misspelled`, name the wordform in `wordform` instead: `{"decision":"misspelled","wordform":"<wordformId>"}`. A misspelling is word-level: it sets the wordform's spelling status to Incorrect. Record the intended form with it, as `intendedForm` with its `form` and the `writingSystem` tag, and a `note` saying why: `{"decision":"misspelled","wordform":"<wordformId>","intendedForm":{"form":"kita","writingSystem":"ceb"},"note":"Bible 2019 reads kita here"}`. The form and note are kept as decision evidence on the operation (tier `misspelled`) and read back with `motif evidence show <wordformId>`. A writing system the project lacks, a blank form, or a form equal to the wordform's own spelling is refused. A lane marks every attested word it deliberately does not parse this way, and records the call with `guide decide` under the Guide section "Spelling variants and non-standard forms"; `motif query wordforms --where spelling-status=incorrect` lists them.

To store a parser reading as a new analysis in the unknown state, name the wordform and the reading's ordered morphs by exact identity: `{"decision":"add-reading","wordform":"<wordformId>","morphs":[{"form":"<allomorphId>","msa":"<msaId>","inflType":"<inflTypeId>"}]}`. Each morph names at least one of `form`, `msa`, `inflType` or `guessedString`. A reading that already has a stored analysis is refused. The result lists the new analysis in `createdObjects`; use that identity to approve or disapprove it in the same Draft.

To clear a mark, use `{"decision":"clear-misspelled","wordform":"<wordformId>","note":"..."}`. It returns the spelling to undecided, keeps the note as evidence, and is refused when the wordform is not marked misspelled. To correct a mark, clear it, then mark it again with the right intended form.

The command uses the same operations a collected word change does. Finish the Draft, inspect its Dry Run, and review it. A person Applies the Proposal. An Autonomous run (`--autonomous` or `MOTIF_AUTONOMOUS=1`) may Apply it too, with `--message`, once the newest Trial's declared gate is green; that is the same gate every other edit meets.

## Answers about a Trial's changes

To answer what the newest Trial changed, name a change or a signature group from its readings instead of a stored analysis: `{"decision":"approve","change":"<changeId>"}` or `{"decision":"disapprove","group":"<groupId>"}`; `misspelled` takes the same. An id the newest Trial does not hold is refused as `analysis-decision.change-not-in-trial`. When FieldWorks lacks the analysis, Apply creates it. For many answers at once, `--changes-tsv <file>` takes one per line, tab separated: `change` or `group`, the id, the decision (or `endorse`), and an optional rationale.

Who answers decides what Apply writes. A person's call (no `--autonomous`, no `MOTIF_AUTONOMOUS=1`) becomes the default user's evaluation. An MCP call or an Autonomous CLI call is the Motif assistant's and becomes an evaluation by the separate Motif assistant agent, never the default user's. A person's Answer that reverses an earlier person's decision, and any Answer by the assistant that reverses one, is a Correction and needs a `rationale` (`analysis-decision.rationale-required`). The assistant's Correction is pending: it changes nothing and Apply refuses (`apply.pending-corrections`) until a person records an answer on that change. `{"endorse":true,"change":"<changeId>"}` turns the assistant's opinions on the change into the default user's; only a person endorses, so it is a CLI-only form that the MCP tool does not take. An endorse by the assistant is refused as `analysis-decision.endorse-person-only`, and one with no assistant opinion to endorse as `analysis-decision.nothing-to-endorse`. A word FieldWorks does not hold keeps its answers in the Motif store, written at Apply.

Answers do not change `intentDigest`, which covers the Proposal's grammar operations only; `answersDigest` pins the Answers, so recording one does not make the Trial stale.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.
