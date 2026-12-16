# ADR 0047 — Issues and epics are Notebook records, recognised by their own fields

**Status:** Accepted, 2026-12-15 (owner decision, #1699). Supersedes [ADR 0043](0043-an-issue-is-kept-in-the-project-and-is-never-applied.md) D1; the rest of ADR 0043 now describes issues (slice 3 renamed it). The data text also holds `effect` and `question`, and the writer, the interpretation rule and `issue comment` are in ADR 0043 D1a.

Issues and epics are kept inside the FieldWorks project as ordinary Notebook records, so they travel with the project and are never mistaken for linguistic data.

## Context

ADR 0043 D1 kept the Backlog in the Motif store so that a lane's working list would not appear in the project, change its digests, or travel to colleagues. The store sits beside one project on one machine, so the list does not follow Send/Receive and is lost with the machine. The owner decided that issues travel with the project.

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
