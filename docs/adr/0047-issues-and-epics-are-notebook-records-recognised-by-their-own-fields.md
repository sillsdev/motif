# ADR 0047 — Issues and epics are Notebook records, recognised by their own fields

**Status:** Accepted, 2026-12-15 (owner decision, #1699). Supersedes the deleted earlier decision that kept the Backlog in the Motif store; the Backlog rules that still hold in code until the rename in #1699 are D7 to D12 below.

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

The merge works per field, so a status change and a move are separate fields: `MotifIssueNumber`, `MotifIssueStatus`, `MotifIssueParent`, `MotifIssuePos` and `MotifIssueData` (machine-written scope, words, links, labels, closure text and author). They are String fields on `RnGenericRec`, listed in one place in code (`MotifIssueSchema`).

### D3a. The data block and the position have one format

`MotifIssueData` is one String field holding `key: value` lines. A line break is `\n`, `\r\n`, `\r`, U+2028 or U+2029 (FieldWorks stores a typed break as U+2028). A key is lower-case ASCII `[a-z][a-z0-9-]*` from a fixed list in `MotifIssueData.Keys`. A value is one line, may contain `: `, and has its leading and trailing spaces trimmed. Multi-line text (the description, the closure paragraph) lives in the record's own fields, never in the data. An empty block, a line without a key, an unknown key or a repeated key refuses that record's data by name and keeps its raw text; nothing is repaired. `MotifIssuePos` is an integer, compared as a number; text that is not an integer counts as a missing position and keeps its raw text.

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

## The Backlog until the rename (carried from the deleted earlier decision)

Until #1699 moves them into FieldWorks, the Backlog's items live in the Motif store (four tables: items, defined labels, the labels on items and Proposals, and links), and nothing in it writes the FieldWorks project. The store keeps and carries them through upgrades (ADR 0046 D6). Its reasons for the store, that a lane's list would otherwise appear in the project and move its digests, are what D1 to D6 reverse.

### D7. An item is separate from a Proposal

An item carries no operations and is never applied. It is Done when a Proposal that resolves it is applied, read when the item is shown, so Apply writes nothing to the Backlog. It may also be closed by hand as Done, Answered (a question and its answer, optionally citing a Guide section) or Dropped (with a reason, optionally superseded by or merged into another item). A Draft or Proposed Proposal that resolves an open item is shown on it. A discarded Draft leaves no trace, and the item reads Open again.

### D8. Ids are permanent

Items are never deleted. The next id is one more than the highest ever issued, and an import keeps the ids it reads, so a closed item's id is never reused and an expect-file reason may cite `BI-n`.

### D9. Links and the blocked flag

Link kinds are resolves (Proposal to item), blocked-by (an item or an engine issue reference, kept as text), found-during, follow-up-of, a Guide section, and needs-decision (a role and a question). Only blocked-by blocks, and an item blocker stops blocking when closed. A needs-decision link never blocks the item, its parent or its roll-up; clearing it keeps the link with the recorded answer. Blocked-by links and parents may not form a loop.

### D10. Parents are items only

An item has at most one parent. Children are ordered, and a parent shows `n of m done`. A parent cannot be closed by hand while a child is open; a drop may cascade, in one transaction. Apply writes nothing here, so an item resolved by an applied Proposal reads Done with its open children still counted in its roll-up.

### D11. The store upgrade carries the Backlog

The tables are authored workflow data, so the schema step that adds them lists them as carried ([ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) D7). An older store simply holds no items. Export and import as JSON lines move a Backlog between stores.

### D12. A Draft or Proposal carries labels and links in the same tables

The tables are keyed by an owner id, `BI-n` for an item and a Proposal's id for a Draft or Proposal. A Proposal takes the link kinds that fit it (not part-of: its place in a plan is the item it resolves). Its blocked-by is a flag and refuses nothing. An MCP caller changes only a Proposal it created (`proposal.not-yours`), a person at the CLI any; a resolves link also needs the item to be the caller's own, because it decides when the item reads Done. Labels and links go with the Proposal when it is discarded or deleted, and are not in the Backlog export.

The rig can ask `backlog list --found-during <ref> --open --json` to check that an expect-file reason cites an item that exists, is Open and is linked found-during; the gate itself comes later.
