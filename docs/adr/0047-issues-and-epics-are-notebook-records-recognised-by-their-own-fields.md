# ADR 0047 — Issues and epics are Notebook records, recognised by their own fields

**Status:** Accepted, 2026-12-15 (owner decision, #1699). Supersedes the deleted earlier decision that kept the Backlog in the Motif store. The `issue` verbs write the records; D7 to D13 say how.

Issues and epics are kept inside the FieldWorks project as ordinary Notebook records, so they travel with the project and are never mistaken for linguistic data.

## Context

That decision kept the Backlog in the Motif store so that a lane's working list would not appear in the project, change its digests, or travel to colleagues. The store sits beside one project on one machine, so the list does not follow Send/Receive and is lost with the machine. The owner decided that issues travel with the project.

Two merges were run with the real Chorus and FLEx Bridge on a synthetic project. With issues as sub-records, moving an issue to another epic while the other side edited it made a copy without the edit. With every issue a top-level record whose parent and position are plain fields, no record was copied or lost, and each conflict was reported.

## Decisions

### D1. Every issue is a top-level Notebook record

An issue or epic is an `RnGenericRec` owned directly by the Notebook, with no sub-records. Its parent's guid and its position are fields of the record, so a move is an ordinary edit. The record guid is the identity; the number is for display.

### D2. An issue is recognised by its reserved fields, never by its Type

A record is an issue when its `MotifIssueNumber` field is filled. A person can retype or retitle a record in FieldWorks without changing that. The record type "Motif issue" is for the Notebook browse view only, and has one fixed guid on every machine so two clones that each create it merge to one.

### D3. The fields are separate where two people may edit independently

The merge works per field, so a status change and a move are separate fields: `MotifIssueNumber`, `MotifIssueStatus`, `MotifIssueParent`, `MotifIssuePos` and `MotifIssueData` (machine-written scope, words, size with its origin and corpus, links, labels, closure text and author). They are String fields on `RnGenericRec`, listed in one place in code (`MotifIssueSchema`).

### D3a. The data block and the position have one format

`MotifIssueData` is one String field holding `key: value` lines. A line break is `\n`, `\r\n`, `\r`, U+2028 or U+2029 (FieldWorks stores a typed break as U+2028). A key is lower-case ASCII `[a-z][a-z0-9-]*` from a fixed list in `MotifIssueData.Keys`. A value is one line, may contain `: `, and has its leading and trailing spaces trimmed. Multi-line text (the description, the closure paragraph) lives in the record's own fields, never in the data. An empty block, a line without a key, an unknown key or a repeated key refuses that record's data by name and keeps its raw text; nothing is repaired. `filed-by: finalize` marks an issue that `proposal finalize` filed to track a Proposal (D13); it is a data key, not a label, so editing labels never removes it, and a published site may hide such issues. `issue show` and `issue list` return it as `filedBy`, `issue list --without-finalize-filed` leaves those issues out, and only `issue edit --clear-filed-by` removes it, once the issue has become a planned one. `numbered: given` marks an issue added under a number the caller gave; only such an issue lets a repeat of the add finish taking over old links (D12). `MotifIssuePos` is an integer, compared as a number; text that is not an integer counts as a missing position and keeps its raw text.

### D4. `project initialize` creates them

Through its definition-only path (ADR 0003 D7, D8: FLEx closed, recovery copy, proof) it creates the fields, the Notebook and its record types list if an old project has none, and the issue record type. It is safe to run again and on a project where another machine already created them.

### D5. Issue records stay out of the Baseline digest

Issue records and the issue record type are not part of the Baseline semantic digest, so creating, editing, moving or closing an issue leaves every stored Trial and Assessment valid. Ordinary Notebook records, Motif's judgment records and the "Motif change" note are digested as before, and a project without issues digests as it did, with one exception. The Notebook's record-type list is left out while it is empty, has no abbreviation and holds nothing but the issue type, so initializing a project never moves its digest. A project that already held such an empty, unabbreviated list digests differently once, so its stored Trials go stale until a new `baseline capture`. There is no shim for it.

### D6. What the reader must handle

The merge can produce, without a conflict report, a parent loop, a deleted parent, two issues in one position and two with one number. Reading will show them at the top level with a warning, order by position, number and record id, and renumber the newer duplicate. This ADR stores the data; reading and writing follow in later changes.

## Consequences

- An initialized project gains five custom fields on Notebook records and a "Motif issue" record type, visible in FieldWorks.
- A conflict between two people's edits of one field shows in FieldWorks under View Project Messages; Motif does not read those notes.
- Each save in FieldWorks rewrites the project file, so issue changes are written together.

## Writing and reading issues

### D7. An issue is separate from a Proposal

An issue carries no operations and is never applied. It is closed by hand as Done, Answered (a question and its answer, optionally citing a Guide section) or Dropped (with a reason, optionally superseded by or merged into another issue). Marking an issue Done when a resolving Proposal is applied is a later step of #1699; until then Apply writes nothing to an issue. A Draft or Proposed Proposal that resolves an open issue is shown on it.

### D8. Each write is one unit of work under the project lease

A write holds the project's apply lease from before the project loads until after it saves, so two Motif writers never take one number or lose each other's edit. The write saves the project, so it is not on FieldWorks' undo stack. It is refused as `project.in-use` while FieldWorks or another writer holds the project, and as `apply.reconciliation-needed` while an Apply could not be confirmed as saved, because restoring the copy kept from it would lose the write. The lease is an exclusive lock on a file beside the project: it holds between processes that see one file system and lock the same way, not between hosts sharing a folder, or between Windows and WSL.

A write that saves a project the last Apply's restore point still matched records the new digest beside the first, under the same lease. `store restore-point` then refuses as `store.restore-point-issue-changes` until `--drop-issue-changes` accepts the loss, and keeps the replaced file. Any other change to the project leaves the point stale.

Issues are never deleted. The next number is one more than the highest in the project.

### D9. Text and links are the record's own

The description is FieldWorks Markdown written into the record's Description, so styled runs, other writing systems and `silfw://` links are kept. Closing notes, comments, interpretations, questions and answers are FieldWorks Markdown in the record's own fields. A paragraph the Markdown writer cannot express is read as plain text with a finding. Links between issues are also named in the record's See Also field, which FieldWorks shows as links.

Link kinds are resolves (Proposal to issue), blocked-by (an issue or an engine issue reference), found-during, follow-up-of, a Guide section, and needs-decision (a role and a question). Only blocked-by blocks, and an issue blocker stops blocking when closed. Blocked-by links and parents may not form a loop. An issue has at most one parent; children are ordered and a parent shows `n of m done`; a parent cannot be closed while a child is open, and a drop may cascade.

### D10. The record says who wrote, never whose account

The project file may be published, so what the issue verbs write holds no account or git identity: `cli` for a person at the command line, `cli:<name>` with the name from `--person`, `MOTIF_AGENT` or the lane, `cli-agent` or `cli-agent:<name>` for an autonomous agent, and the MCP caller's identity. It is a claim, not proof. An agent changes only issues recorded under its own identity; unnamed agents share `cli-agent`. A named MCP agent (same lane and agent name) is the same identity in a later session; an unnamed one is only the session that wrote. A person may change any.

### D11. An agent says how it read the request

An agent's write other than a comment carries `--interpretation`, kept as a dated note on the issue; without it the write is refused as `issue.interpretation-required`.

### D12. A Draft or Proposal keeps labels and links in the store

They are keyed by the Proposal's id in the label and link tables beside the project, which the store upgrade carries ([ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) D7). An MCP caller changes only a Proposal it created, and an autonomous agent's resolves link needs the issue to be its own. A resolves link held here shows on its issue beside the issue's own resolved-by link.

A link to an issue (resolves, blocked-by, found-during, follow-up-of) stores the record's GUID and is shown as `BI-n`; one whose record is not in the project is shown as not in it. Text such as `BI-3` stored by an earlier build is never matched to an issue by number. Only `issue add --number 3` takes it over: it saves the project first and then points those links at the new record, so a stored link never names a record the project does not hold. When the second step fails, the answer says so, and repeating the add with the same number and title creates nothing and finishes it.

The older Backlog item tables are no longer read or written as issues, and nothing moves their rows into a project.

### D13. Finalize records the Proposal in the project

After a Proposal is finalized in the store, `proposal finalize` writes to the project: on the open issues the Proposal resolves it records the mechanism rung and the rungs tried, and when it resolves none it files one, linked to it and marked `filed-by: finalize`. When the Proposal has a resolves link to an issue that is not in the project, it files nothing, so the number stays free, and says so. An agent's finalize changes only its own issues and names the others. It does not save a project that already says so. A project that is open in FieldWorks, busy, not initialized or cannot be saved never fails the finalize: the answer names the reason and the commands that repair it. Issue records are outside the Baseline digest (D5), so this write makes no Trial or Baseline stale.

### D14. A published copy leaves issues out

`project publish` writes a copy without issues; `--keep-label` keeps the labelled ones with number, title, status and description only. The list of kept fields is an allowlist: every other field of a kept record is emptied. A kept record therefore has no data block, and a record with no data block reads as one that holds no data; a block that is filled but cannot be parsed is still refused (D3a). The publisher and `publish-check` share no rule: the check reads the file's XML and reports anything an issue record holds that it does not name, and `publish` deletes a copy the check faults. A kept closed issue whose closing note no longer begins `Closure (`, or whose text links to a left-out issue or quotes its title exactly (12 characters or more), stops the publish, since none can be cut safely. What may name a person or a machine ships and is listed, except a home folder path or the machine's name, which stop it. A former issue with its Motif fields and type cleared cannot be found.
