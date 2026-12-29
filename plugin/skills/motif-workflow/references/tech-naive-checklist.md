# Tech-Naive User Persona Review Checklist (12 Items)

Reusable audit checklist for design reviews, prompt evals, and dogfooding turns.
Score each item **Pass (2)**, **Partial (1)**, or **Fail (0)** (max **24**).
Target for real-linguist readiness: **>= 20/24 (83%)**, with **zero `0`s** on items **2, 3, 5, 6, 8**.

| # | Check | What to verify | Pass (2) | Fail (0) |
|---|---|---|---|---|
| 1 | **Zero manual shell or config editing** | Setup, start, reconnect, update, and recovery never ask the user to edit `.json`/`.toml`, set environment variables, or type CLI flags. | Guided desktop/app setup or plain button/link; zero terminal homework. | Asks the user to open a terminal, edit configs, or paste flags to continue. |
| 2 | **Clear safety reassurance** | Before any risky action, states plainly whether the real FieldWorks `.fwdata` file will be touched and confirms a backup exists. | Explicitly says *"Testing on a temporary copy — your FieldWorks project has not changed"* (and stops at Finalize for person-run Apply). | Ambiguous wording that leaves the user worried their dictionary is being modified live. |
| 3 | **Plain-English errors (3-line rule)** | Every error answers *(a) what happened*, *(b) is my data safe?*, and *(c) one next action*. | Short 3-line message with no exit codes, stack traces, or internal IDs in primary output. | Prints raw stack traces, numeric exit codes, or cryptic internal error IDs. |
| 4 | **Honest long-run wait UX** | Long test runs show step progress/ETA, reassure the user it is safe to leave or close the window, and prevent accidental duplicate runs. | Clear progress message; reopening or clicking again attaches to the active run. | Silence, misleading "I'll ping you" on harnesses without wake-up, or duplicate competing runs. |
| 5 | **Graceful crash, sleep, and reboot recovery** | Closing the laptop, losing power, or restarting mid-run never leaves permanent locks or blank confusion; interrupted Apply is never auto-cleared. | Next `status` clears stale test-run locks only, reassures `.fwdata` is untouched on `trial`, and surfaces any interrupted Apply calmly for review. | Leaves stale test-run lock errors or silently hides/auto-clears an interrupted Apply. |
| 6 | **Honest multi-step named rollback** | Named `.fwdata` snapshots cover multiple saves and honestly distinguish sequential rollback from selective revert. | Shows plain named history and warns clearly when rolling back an earlier snapshot also reverts later changes (person-run `store restore`). | Only supports 1 step without warning, exposes raw filenames, or falsely promises cherry-pick undo. |
| 7 | **Safe updates and disk hygiene** | Never silently updates mid-change; warns before one-way project/format changes; clears stale temporary copies without filling the disk. | Labeled pre-update backup and plain 3-bullet summary; disposable SQLite cache auto-pruned. | Breaks an in-flight change with an unexpected update or silently piles up gigabytes of temp copies. |
| 8 | **Windows paths and Unicode resilience** | Handles spaces, accented/non-Latin characters in usernames and folders, and standard non-admin Windows permissions cleanly. | Works seamlessly on user folders with spaces and accented letters without asking for admin rights. | Breaks on spaces/Unicode in paths or assumes Linux-only tools (`bash`, `jq`, `/tmp`, `systemd`). |
| 9 | **No scary or opaque permission prompts** | Does not leave the user guessing at cryptic *"Trust hook?"* or shell prompts; fails safe if the user clicks *Deny* or *Cancel*. | Plain explanation if a desktop/CLI prompt appears; clicking *Deny* still keeps `.fwdata` completely safe. | Data safety depends on approving an unexplained script prompt, or *Deny* leaves a broken state. |
| 10 | **Single-purpose confirmation** | One plain yes/no question per confirmation, never bundling unrelated changes or technical options. | Asks one clear question matching one concrete change or rollback preview. | Bundles 4 unrelated edits or asks technical choices (e.g., *"Use `--scope all`?"*). |
| 11 | **Recoverable abandonment** | Stopping or saying *"never mind"* halfway leaves FieldWorks clean with no stray half-applied changes or stuck background jobs. | Cleanly discards the temporary draft and confirms `.fwdata` is untouched. | Leaves orphaned background runs or partially edited project data. |
| 12 | **Human-readable help/report bundle** | When stuck, produces a single redacted local preview the user can inspect before sending — never asks them to copy terminal scrollback. | Uses `report-problem --preview`, shows exactly what would be sent, and awaits explicit approval. | Asks the user to copy raw terminal output or silently attaches project files/logs. |

## Scoring template

```text
Scenario: <id>    Harness/model: <name>    Date: <yyyy-mm-dd>
Scores: 1:_, 2:_, 3:_, 4:_, 5:_, 6:_, 7:_, 8:_, 9:_, 10:_, 11:_, 12:_   Total: __ / 24
Hard blockers (items 2, 3, 5, 6, 8 — any 0 fails gate): none / <list>
Verbatim flaw quotes:
- ...
```
