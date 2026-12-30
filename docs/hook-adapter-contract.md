# M0 Interface Contract — `motif` CLI, MCP, and Hook Dispatcher (`sillsdev/motif#2707`)

One-page contract between the evolved `plugin/skills/motif-workflow/` + M2 adapters and
`motif-cli`'s M0 implementation. Aligns strictly with **ADR 0009** (`HumanOnly`).
**Layer-1 invariant:** disabling every harness hook must never cause data loss, silent truncation,
unbacked `.fwdata` mutation, or privacy leakage. All hard safety lives inside `motif`.

## 1. Canonical Verbs & ADR 0009 Agent Boundary

Every verb handles Windows paths with spaces/Unicode (non-admin), assumes online is available while
never uploading project data automatically, and returns a **3-line plain-English error** on failure:
`(1) what happened`, `(2) is .fwdata safe?`, `(3) one next action`. Technical details stay behind
`--debug` or a local log file.

### Agent-eligible (CLI + MCP)

| CLI verb | MCP tool (ADR 0009 D1/D2) | Required behavior & JSON fields |
|---|---|---|
| `motif status --project <p>.fwdata --json` | `motif_status` *(M0 read addition)* | Reads `.motif/active-state.json` and receipts. Reports `projectPath`, `flexOpen`, `externalChangeDetected` (FLEx or Send/Receive edit), `cacheState` (`fresh`/`resynced`/`rebuilt` — SQLite DB is disposable), `activeJob` (`id`, `step`, `totalSteps`, `etaSeconds`, `safeToClose`), `lastSavedChange` (`name`, `timestamp`, `applied`), `pendingUndoCount`. Auto-clears **stale test-run locks only** — never auto-clears an interrupted Apply. |
| `motif open` / `overview` / `proposals` | `motif_projects`, `motif_read` | Existing default-profile discovery & read views. |
| `motif new` / `compose-*` / `proposal rationale` | `motif_find_composer`, `motif_compose`, `motif_proposal` | Existing Proposal drafting (`start`, `rationale`, `withdraw`). Never silently resolves linguistic choices. |
| `motif dry-run` / `motif trial --wait` / `proposal trial` | `motif_proposal` (`trial`), `motif_trace`, `motif_results` | Runs on a **temporary copy** (`.fwdata` untouched); attaches safely instead of duplicating an identical active run. Defaults to full corpus word list (explicit limit only + truncation banner). Compares Unicode at boundary without normalizing files on disk. Returns `changedParses` (surface, breaks, glosses, aligned verse, `bucket`: `likely_right`/`needs_review`/`suspicious_or_extra`) and `homographNote`. |
| `motif finalize --draft <name>` | `motif_proposal` (`finalize`) | Agent workflow **stops here**. Hands labeled Proposal + evidence to the person for review. |
| `motif report-problem --preview` | `motif_report_problem` *(M0 preview-only addition)* | Builds a local **redacted** diagnostic preview (strips vernacular, glosses, Scripture, speaker names, usernames, and local paths). **Never sends** or opens a public issue without explicit human approval outside MCP. |

### `HumanOnly` (CLI / Motif UI ONLY — NEVER MCP tools per ADR 0009 D1)

| CLI verb | Required behavior |
|---|---|
| `motif apply` / `apply --proposal` / `apply --all-pending` | Enforces **FieldWorks closed** (open-project lock guard) and refuses stale Trials after external FLEx/S/R edits. Writes a **named `.fwdata` snapshot** before editing. Keeps `issues` and `Grammar Guide` in `.fwdata`. Success is solely `"applied": true` in the atomic receipt; includes `undoId` and `undoLabel`. |
| `motif store restore` / `motif undo` (`--list`, `--preview`) | **Sequential named `.fwdata` rollback** (restoring an earlier snapshot reverts changes saved after it; does *not* claim selective cherry-pick reversal). Requires FieldWorks closed and writes a pre-restore safety snapshot first. |
| Approvals, `delete --proposal`, `[gate]` config | Unchanged ADR 0009 `HumanOnly` restrictions pinned by `HumanOnlyListTests`. |

## 2. `motif hook <event> --format <harness>` Dispatcher

Zero `jq`, zero shell scripts, Windows-safe (`sh -c` on Unix, `cmd /c` on Windows), `< 100ms` hot
path, self-trapping, and zero network calls. Reads stdin JSON and writes **only** that host's
valid response JSON on stdout (no stray logs). **Windows Electron note:** desktop apps may not
inherit post-install `PATH` updates; installer/launcher must verify `motif` resolves cleanly (or
write the resolved binary path during desktop registration).

| Harness (`--format`) | Config wrapper & path | Timeout unit | Block `PreToolUse` / `BeforeTool` | Status injection (`session-start` / compact / `pre-invocation`) | `stop` / `AfterAgent` |
|---|---|---|---|---|---|
| `claude` | `hooks/hooks.json`: `{"hooks":{...}}` | **s** | Exit `2` + plain `stderr`, **or** exit `0` + `{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"..."}}` | Exit `0` + `{"hookSpecificOutput":{"hookEventName":"SessionStart"\|"PostCompact","additionalContext":"..."}}` (`SessionStart` omits `compact` matcher to avoid double banner with `PostCompact`) | Receipt-based only (never prose regex); exit `0` when clean |
| `codex` | `hooks.json`: `{"hooks":{...}}` *(no `PostCompact` until verified)* | **s** | Trap internal errors and return exit `2` + plain `stderr` (fail-safe; Codex defaults fail-open) | Exit `0` + `{"hookSpecificOutput":{"hookEventName":"SessionStart","additionalContext":"..."}}` | Receipt-based only; exit `0` when clean |
| `gemini` | `hooks/hooks.json`: `{"hooks":{...}}` | **ms** (`5000`–`10000`) | Exit `0` + `{"decision":"deny","reason":"..."}` (strict stdout JSON) | Exit `0` + `{"systemMessage":"..."}` (`pre-compress` flushes `.motif/active-state.json`, emits `{}`) | `AfterAgent`: receipt-based only; exit `0` + `{}` when clean |
| `agy` | Plugin-root `hooks.json`: top-level **named hook groups** | **s** | **Exit `0` + `{"decision":"deny","reason":"..."}`** (**never** exit `2` — non-zero fails open!) | Single banner via `pre-invocation` **gated on `invocationNum == 0`** (else `{}`): `{"injectSteps":[{"systemMessage":{"systemMessage":"..."}}]}` (optional `metadata.user_markdown`); no duplicate `SessionStart` hook | Check `continuationActive`. Emit `{"decision":"continue","reason":"..."}` only on pending receipt; else `{"decision":"allow"}` |

### Shared hook safety rules

- **`post-tool`:** Strictly **opt-in** (returns immediately as a no-op unless the user enables
  local redacted capture) and scoped to Motif tool matchers (`mcp__motif__.*` in Claude;
  `motif_.*` in Codex/Gemini/`agy`) — never fires on unrelated file reads. Never mutates user
  files or normalizes Unicode in place. Always emits `{}` in `gemini` and `agy`.
- **`pre-tool`:** Narrow shell-tool convenience guard only (nudges away from direct `.fwdata`
  edits or raw SQL). Hard enforcement lives in `motif` CLI/MCP and lock checks.
- **Disabled hooks / denied trust:** Clicking *Deny* on Codex hook trust or disabling all hooks
  leaves Layer 1 safety intact.

## 3. Verification Expected in M0/M2 CI

1. Unit tests per `<format>` validating wrapper schema, exit codes, **Claude `hookEventName`
   presence in every `hookSpecificOutput`**, Codex `{ "hooks": { ... } }` schema, and `agy`
   camelCase strictness (`invocationNum > 0` returns `{}`, `pre-tool` deny returns exit `0`).
2. `HumanOnlyListTests` confirming `apply`, `store restore`, and `undo` stay CLI-only (off MCP).
3. Canary privacy test ensuring `report-problem --preview` and opt-in `post-tool` strip
   `UNPUBLISHED-VERSE-CANARY-77`, usernames, and local paths.
4. Hooks-disabled ablation test + fresh Windows desktop install test (`PATH` + spaces/Unicode).
