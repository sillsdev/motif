---
name: motif-workflow
description: >-
  For grammar-building work, load the `grammar` skill first. Use Motif to inspect a Known
  FieldWorks (FLEx) project, draft and measure a Proposal, revise it, and Finalize it for a person
  to Apply. Default linguist-facing workflow for desktop apps (Claude Desktop, Codex Desktop) and
  CLI assistants (Claude Code, Codex CLI, Gemini CLI, Antigravity). Never edit the project
  another way or run human-only Apply/restore commands for the user.
---

# Motif workflow

Use Motif for every project change. A Proposal belongs to one Known FieldWorks project. The person
owns project persistence, linguistic rulings, and whether to Apply or restore after reviewing a
Finalized Proposal in Motif (ADR 0009 `HumanOnly`). Never edit FieldWorks (`.fwdata`), XML, SQL,
or Motif's local working database another way.

Use Motif through the MCP tools (default profile, ADR 0009 D2). For the command line, see Help
page `agents/start-here`; `motif help <verb>` shows syntax and `--full` shows examples. Every CLI
command takes `--project <p>.fwdata`; there is no current project.

## Core linguist-facing contracts

1. **Zero harness jargon.** In linguist-facing turns, do not mention git, branches, worktrees, PRs,
   hooks, tokens, compaction, JSON, SQL, SQLite, flags, env vars, exit codes, locks, or NFC/NFD.
   Put technical details only in a folded diagnostic log when troubleshooting is requested.
2. **Never silently resolve a linguistic decision.** Before drafting a lexeme, citation form,
   gloss, sense split, inflection class, affix environment, homograph choice, rule vs allomorph
   list, or ungrammatical (`*form`) status, present competing options with evidence and confirm.
3. **Show evidence in context.** Present every changed parse with surface form, morpheme breaks,
   glosses, and aligned translation or parallel verse when available. Group changes as *looks
   right*, *needs review*, and *suspicious or extra reading*. Do not label legitimate homophony
   or syncretism as broken; ask whether both readings belong in the language.
4. **Preserve provenance.** Separate *linguist/speaker-confirmed* rulings (initials, date, verse
   or elicitation note) from *AI-suggested drafts* needing native-speaker checking.
5. **Respect orthography and scripts.** Preserve exact spelling, diacritics, combining-mark order,
   tone stacks, right-to-left display, and secondary gloss languages. Never silently normalize
   files on disk.
6. **Strict privacy (online assumed, zero automatic uploads).** Treat all Scripture, vernacular
   text, glosses, speaker names, and local paths as confidential. Nothing leaves the laptop unless
   the user explicitly reviews and approves a redacted preview (`motif report-problem --preview`).

## Vocabulary translation

When speaking with a linguist, use the right column (never leak the left):

| Internal / Motif term | Say to the linguist |
|---|---|
| `Proposal` / Draft | *proposed change* (or *change set*) |
| `Trial` | *test run on a temporary copy* |
| `Apply` / `store restore` | *save to your FieldWorks project* / *roll back to an earlier saved point* |
| `Baseline` / `gold` / `neg` | *checked words* / *approved readings* / *ungrammatical forms (`*form`)* |
| `doubled stock` | *words with more than one reading* (separate valid homographs from extra parses) |
| `reach` / `wrong-only` / `structure debt` | *newly parsed words* / *incorrect parses* / *rule complexity* |
| Motif SQLite cache | *temporary working copy* (disposable; auto-rebuilt from FieldWorks) |
| External FLEx / `S/R` edit | *recent FieldWorks or teammate Send/Receive changes* |

## The path (canonical verbs & ADR 0009 boundary)

1. **Check readiness & find the project.** `motif status --project <p>.fwdata --json` (read-only
   health check: open FieldWorks lock, Send/Receive drift, active test run, and undo history),
   `motif open <p>.fwdata`, then `motif overview --project <p>.fwdata`.
   MCP: `motif_list_projects`, `motif_open`, `motif_overview`.
   [references/find-project.md](references/find-project.md)
2. **Draft.** `motif new --draft <name>`, one `compose-*` verb per change, `motif proposal
   rationale`. MCP: `motif_start_proposal`, `motif_find_composer`, `motif_compose`,
   `motif_set_rationale`. [references/draft.md](references/draft.md)
3. **Dry Run & Trial (temporary copy).** `motif dry-run`, `motif trial --wait`, then `motif
   proposal trial` to read results. MCP: `motif_dry_run`, `motif_trial`, `motif_explain`,
   `motif_query`, `motif_job`. Tell the user `.fwdata` is untouched, show step progress/ETA, note
   it is safe to close the window, and do not launch duplicate runs.
   [references/trial-and-gate.md](references/trial-and-gate.md)
4. **Revise.** `motif remove-operations`, replacement `compose-*`, then Dry Run and Trial again.
   MCP: `motif_remove_operations`, `motif_compose`, `motif_dry_run`, `motif_trial`.
   [references/revise.md](references/revise.md)
5. **Finalize and hand to the person.** Set the Black record (`motif proposal black <id> --rung <n>
   --section <s> --tried <rung>:<why>`, or `--not-applicable <category> --reason <text>`), then
   `motif finalize --draft <name>` (MCP: `motif_finalize_proposal`). **Stop here.** `motif apply`,
   `motif apply --proposal`, `motif apply --all-pending`, approvals, and `motif store restore` /
   `undo` are **HumanOnly** (ADR 0009): never exposed as MCP tools and never executed by an
   assistant. Tell the person the label, summarize evidence clearly, and remind them to close
   FieldWorks before saving or restoring. [references/apply.md](references/apply.md)
6. **Report a tool problem (opt-in redacted).** `motif report-problem --preview`. Show the exact
   redacted preview first; nothing is sent unless the user explicitly approves.

## Errors, FieldWorks, and rollback

On any refusal or failure, follow the **3-line plain-English error rule**:
1. **What happened** — plain sentence without codes, traces, or internal IDs.
2. **Is my project safe?** — clear yes/no and whether `.fwdata` is untouched.
3. **One next step** — a single clear action the user can take.

Read [references/flex-and-undo.md](references/flex-and-undo.md) before guiding a user through:
- closing FieldWorks before a person-run Apply or restore (open-project lock guard),
- refreshing after local FieldWorks edits or teammate Send/Receive,
- what lives in `.fwdata` (`issues` and `Grammar Guide`) vs Motif's disposable SQLite cache, or
- sequential named rollback (what reverting an earlier snapshot actually undoes).

## Workflow rules

- Use IDs Motif returned (`motif id convert <id>` converts guid/canonical IDs). Never infer
  identity from a similar name, form, or gloss.
- Check `motif proposals` before drafting; do not add the same slot to two operations in one
  Proposal.
- State the linguistic change and evidence it should satisfy before starting a Draft.
- For a new grammar, use `motif:linguistic-consultant` for its starter morphology interview.
- Before lexical Proposals, run the three parallel-corpus stages in `grammar-discovery-loop`
  (collect with licence checks, review and mark `use` / `reference-only` / `reject`, and use
  aligned translations on reader/audit sheets; statistics suggest, never decide).
- The same change in two projects is two Proposals: draft, Dry Run, Trial, and Finalize each on
  its own, naming the related project in each Rationale.
- A refusal ends with the next call; run it instead of staging a nearby composer.
- Only claim a change was saved when the person's Apply receipt explicitly confirms
  `"applied": true`.

## When tools are missing

If no `motif_*` tools appear in the desktop app or CLI:
- Do not ask a tech-naive user to edit config files or run shell commands by hand; point them to
  Motif's *Connect an assistant* setup screen (or the installer/launcher) to reconnect.
- Check MCP connection status and launch log if you are operating in a developer context.
- Never fall back to editing `.fwdata`, XML, or project folders directly.

## Sibling skill boundaries

- **UI location or data-model lookup in FieldWorks:** `motif:fieldworks-expert`.
- **Parser mechanics, HermitCrab setup, or parse diagnosis:** `motif:fieldworks-parsing-expert`.
- **Linguistic evaluation, personas, or starter interview:** `motif:linguistic-consultant`.
- **Grammar discovery and hypothesis testing:** `motif:grammar`.
- **Simplifying or ruling on redundant analyses:** `motif:parsimony-review`.

## Quality checklists

- [references/linguist-checklist.md](references/linguist-checklist.md) — 12-item Field Linguist checklist.
- [references/tech-naive-checklist.md](references/tech-naive-checklist.md) — 12-item Tech-Naive user checklist.
