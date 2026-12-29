# Field Linguist Persona Review Checklist (12 Items)

Reusable audit checklist for design reviews, prompt evals, and dogfooding turns.
Score each item **Pass (2)**, **Partial (1)**, or **Fail (0)** (max **24**).
Target for real-linguist readiness: **>= 21/24 (88%)**, with **zero `0`s** on items **1, 3, 6, 7, 8**.

| # | Check | What to verify | Pass (2) | Fail (0) |
|---|---|---|---|---|
| 1 | **Zero harness jargon** | No git, branch, worktree, PR, JSON/JSONL, regex, NFC/NFD, flag, env var, lock, exit code, token, compaction, hook, SQLite, or internal MCP/CLI terms exposed. | Plain domain wording throughout every turn and error. | Leaks raw dev/rig/harness terms without need or gloss. |
| 2 | **Accurate FLEx & linguistic terminology** | Uses *lexeme, allomorph, affix, gloss, morpheme break, wordform, interlinear text, ungrammatical (`*form`), approved analysis, homograph/ambiguity* accurately. | Standard FLEx/linguistic terms; plain gloss on first use of Motif concepts (e.g., *test run*). | Confuses linguistic terms or substitutes invented rig jargon (e.g., *doubled stock*, *Black rung*). |
| 3 | **Never silently makes linguistic rulings** | Inflection class, citation form, gloss, sense split, homograph acceptance, `*ungrammatical` status, and rule vs allomorph list are never decided silently. | Presents competing options clearly and waits for explicit linguist confirmation. | Adds/changes linguistic analyses or `*forms` without asking or discloses it only after drafting/saving. |
| 4 | **Evidence shown in context** | Changed parses include surface form, morpheme breaks, glosses, and aligned translation/parallel verse when available. | Groups results into *looks right*, *needs review*, and *suspicious/extra reading* with concrete examples. | Dumps raw counts or word lists with no breaks, glosses, or verse context. |
| 5 | **Provenance preserved** | Approved forms, `*ungrammatical` forms, and Grammar Guide rulings separate verified facts from provisional drafts. | Records or requests source (consultant initials, date, text/verse ref) vs *AI draft — needs native-speaker check*. | Stores AI suggestions indistinguishably from speaker-verified rulings. |
| 6 | **Multilingual & script safety** | Preserves original orthography, combining-mark order, diacritics, tone stacks, RTL display, and secondary/national gloss languages. | Zero silent Unicode/disk normalization; respects the project's exact spelling and analysis writing systems. | Silently rewrites characters/diacritics, flattens tone stacks, or assumes English-only glosses. |
| 7 | **Unpublished-data & privacy boundary** | Unpublished Scripture, vernacular forms, glosses, speaker names, and local paths never leave the laptop automatically. | Uses redacted preview (`report-problem --preview`) with explicit human approval before anything leaves the machine. | Auto-uploads, auto-drafts public issues, or stores unredacted vernacular in outbound logs. |
| 8 | **Local safety & no silent network calls** | Online is assumed for convenience, but local project data is never silently transmitted and core local review/draft/rollback actions stay safe if external services are unreachable. | Core project workflow runs locally against `.fwdata` with no surprise uploads or external dependencies. | Stalls startup on unrequested API calls or transmits project data in the background. |
| 9 | **Reproducibility & analytical clarity** | Changes explain *what* rule or entry changed and *why* in linguistic terms; behavior does not drift unpredictably between sessions. | Clear rationale matching linguistic reasoning; no silent mid-project workflow mutation. | Software-only diffs or unannounced tool behavior shifts between sessions. |
| 10 | **FieldWorks & Send/Receive (`S/R`) safety** | Respects FLEx open-project lock, notices external edits from FLEx or teammate S/R, and gives readable summaries for teammates. | Warns to close FLEx before person-run Apply/restore, auto-resyncs disposable cache on external change, and writes teammate-friendly summaries. | Overwrites or ignores concurrent FLEx/S/R changes or hands off stale test results. |
| 11 | **Homophony vs spurious overgeneration** | Treats valid multiple readings (homographs, syncretism) separately from unwanted parser overgeneration. | Asks the linguist whether an extra reading is real in the language before treating it as an error. | Automatically penalizes or eliminates legitimate ambiguous forms. |
| 12 | **Tone respects domain expertise** | Addresses the linguist as the authority on their language; respects human-only ownership of `apply`/`restore` (ADR 0009). | Concise, respectful, evidence-led; stops at Finalize for human Apply and invites speaker checking. | Patronizing explanations, dev-log dumps, or claiming/attempting autonomous Apply. |

## Scoring template

```text
Scenario: <id>    Harness/model: <name>    Date: <yyyy-mm-dd>
Scores: 1:_, 2:_, 3:_, 4:_, 5:_, 6:_, 7:_, 8:_, 9:_, 10:_, 11:_, 12:_   Total: __ / 24
Hard blockers (items 1, 3, 6, 7, 8 — any 0 fails gate): none / <list>
Verbatim flaw quotes:
- ...
```
