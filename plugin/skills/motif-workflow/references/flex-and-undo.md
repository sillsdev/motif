# FieldWorks, Send/Receive, and Named Rollback

Plain-language guide for explaining how Motif protects a FieldWorks (FLEx) project on a
single-user Windows laptop.

## What lives where

- **Your FieldWorks project file (`.fwdata`) is the single source of truth.** It holds your
  lexicon, grammar rules, texts, glosses, recorded **issues**, and your **Grammar Guide**.
  Keep backing up your FieldWorks project as usual (FieldWorks backup or Send/Receive).
- **Motif's local working database (SQLite) is disposable.** It is a temporary speed cache built
  from `.fwdata`. Never back it up, copy it, or share it — if missing or stale, Motif rebuilds
  it automatically from `.fwdata`.

## Who runs Apply and restore (ADR 0009 `HumanOnly`)

- Assistants draft, run test checks on a temporary copy (`trial`), revise, and `finalize` a
  proposed change for your review.
- **Saving (`motif apply`) and rolling back (`motif store restore` / `undo`) are strictly
  person-only actions** run in Motif or the Motif CLI by the human user. An assistant prepares
  the handoff and never runs Apply or restore on the user's behalf.

## Closing FieldWorks before a save or restore (open-project lock guard)

- **Reading and test runs:** Safe while reviewing your notes; `.fwdata` is never modified by a
  `trial` on a temporary copy.
- **Saving (`apply`) or rolling back (`store restore` / `undo`):** FieldWorks must be **closed**
  first so two programs do not write to the project at the same time.
- If Motif reports that FieldWorks has the project open:
  1. Reassure the user that `.fwdata` was not changed.
  2. Ask them to save any open edits and close FieldWorks.
  3. Wait for confirmation before they retry in Motif.
- Never ask the user to delete a lock file by hand.

## Send/Receive (S/R) and external FieldWorks edits

- Editing directly in FieldWorks or running **Send/Receive** between Motif sessions is normal.
- When `motif status` detects that `.fwdata` changed outside Motif, Motif refreshes its
  disposable working copy before trusting results.
- Never hand off a stale test run for Apply after `.fwdata` changed externally. Tell the user:
  > *"Your FieldWorks project changed since the last test run (for example, after an edit in
  > FieldWorks or Send/Receive). I'll refresh the working copy and re-run the check before you
  > save anything."*
- Summarize each Finalized change in plain linguistic terms so teammates reading the next
  Send/Receive comment understand what changed and why.

## Sequential named rollback (honest expectations)

- Before each Apply, Motif records a named snapshot of `.fwdata` (for example, *"Tuesday 14:20 —
  add noun plural suffix"*).
- **Be honest about sequential history vs selective revert:**
  - Rolling back to an earlier named snapshot restores `.fwdata` to that exact point — which
    **also reverts later changes saved after it**.
  - It does **not** automatically cherry-pick change #1 while keeping changes #2 and #3. If the
    user wants to undo only change #1 and keep #2 and #3, explain that clearly: either roll back
    to before #1 and re-apply #2 and #3 as fresh reviewed changes, or draft a targeted reversing
    change that removes only #1's effect.
- Always preview what a restore point affects (including which later changes would be reverted)
  before the person runs `motif store restore` / `undo` with FieldWorks closed.
- Note that Motif takes a safety copy before restoring too, so a mistaken rollback can itself be
  recovered.

## Interrupted test runs vs interrupted saves

- **Interrupted test run (`trial`):** Closing the laptop, losing power, or restarting leaves
  `.fwdata` untouched. On the next `motif status`, Motif clears **stale test-run locks only** and
  explains calmly whether to resume or re-run.
- **Interrupted save (`apply`):** Motif **never** auto-clears an interrupted Apply. Report
  exactly what `motif status` says, never guess that the change succeeded, and wait for the
  person to inspect and reconcile in Motif.
