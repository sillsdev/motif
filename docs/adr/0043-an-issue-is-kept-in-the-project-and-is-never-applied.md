# 0043. An issue is kept in the project, and is never applied

**Status:** Accepted, 2026-12-07; amended 2026-12-16 (owner, #1699 slice 3): the Backlog is now issues, stored as Notebook records by [ADR 0047](0047-issues-and-epics-are-notebook-records-recognised-by-their-own-fields.md), and the verbs are `issue ...`. The old store tables are not moved: there is no move command and no migration, so a lane re-adds its open items from its committed backlog export with `issue add`, and slice 4 drops the Backlog tables. Slices 1 and 1b of #1334 first set this out.

A grammar lane needs a list of the changes it plans and the questions it has open, with the order, the blockers and the progress of each. Today that list is a file a lane edits by hand, and nothing checks that a reason in an expect file points at a real item.

## Decisions

### D1. Issues live in the FieldWorks project as Notebook records

[ADR 0047](0047-issues-and-epics-are-notebook-records-recognised-by-their-own-fields.md) holds the model. Each write is one undoable unit of work, so FieldWorks can undo it, and a write is refused with `project.in-use` while FieldWorks has the project open. Issue records are left out of the Baseline digest.

### D1a. A writer's interpretation

An agent (MCP, or the CLI with `--autonomous`) may add and edit issues without approval, but every agent write carries `--interpretation`: one line on how it read the request. It is refused by name as `issue.interpretation-required` when missing and stored as a dated note in the record's own Discussion, never in the data text. An agent may change only issues it created (`issue.not-yours`), and an autonomous CLI agent is recorded as `cli-agent:<name>`, never as the person's `cli:<name>`; the MCP identity includes the session, so a new session does not own an earlier session's issues; an agent's `--intent` is refused while the intent holds text, as it replaces all of it and could drop what a person added in FieldWorks; a cascading drop checks every issue it would close; `issue comment` lets it add a note to any issue. A person's CLI call needs no interpretation.

### D1b. Text and links are the record's own

The intent is written as FieldWorks Markdown, the Guide's notation, into the record's own Description StText, so styled runs, other writing systems and `silfw://` links are kept as they are. The closing note, comments, interpretations, questions and answers are FieldWorks Markdown too, each kept as paragraphs in its own field after a heading Motif writes as plain text (the date and author, a role, a Proposal name), so only the values Motif inserts itself are never read as Markdown; invalid Markdown is refused before anything is written. A paragraph FieldWorks Markdown cannot write back is shown as plain text with a `text-unwritable` finding. A link from one issue to another is also named in the record's See Also field, so FieldWorks shows it as a link. A link to a Proposal, which is not a FieldWorks object, is a dated "Link" note in the Discussion, such as "resolved-by Proposal plural (id)", with the kind and id kept in the data text.

### D2. An item is separate from a Proposal, as an issue is from a pull request

An item carries no operations and is never applied. It is Done when a Proposal that resolves it is applied (recorded by the Apply step, slice 6) or when it is closed by hand. An item may also be closed by hand as Done, Answered (a question and its answer, optionally citing a Guide section) or Dropped (with a reason, optionally superseded by or merged into another item). A Draft or Proposed Proposal that resolves an open item is shown on it. A discarded Draft leaves no trace, and the item reads Open again.

### D3. Ids are permanent

Issues are never deleted. The next number is one more than the highest in the project, so a closed issue's number is not given to another and an expect-file reason may cite `BI-n`.

### D4. Links and the blocked flag

Link kinds are resolves (Proposal to item), blocked-by (an item or an engine issue reference, kept as text), found-during, follow-up-of, a Guide section, and needs-decision (a role and a question). Only blocked-by blocks, and a blocker that is an item stops blocking when it is closed. A needs-decision link never blocks the item, its parent or its roll-up; clearing it keeps the link with the recorded answer. Blocked-by links and parents may not form a loop.

### D5. Parents are items only

An item has at most one parent. Children are ordered, and a parent shows `n of m done`. A parent cannot be closed by hand while a child is open; a drop may cascade, and the cascade is written in one transaction. The rule binds the Backlog's own close: an item is also Done when a Proposal that resolves it is applied, and Apply writes nothing here, so it cannot refuse on an open child. That item reads Done with its open children still counted in its roll-up, and the roll-up is how to see them.

### D6. The store upgrade carries the Backlog

The tables are authored workflow data, so the schema step that adds them lists them as carried ([ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) D7). The `backlog` verbs, label definitions, export and import are gone; labels are free tokens.

### D7. A Draft or Proposal carries labels and links in the same tables

The label and link tables are keyed by an owner id, `BI-n` for an item and a Proposal's id for a Draft or Proposal, so labels and links on Proposals need no new table. A Proposal takes the link kinds that fit it: resolves (an item it closes as Done when applied), blocked-by, found-during, follow-up-of, a Guide section, and needs-decision. There is no part-of link on a Proposal: its place in a plan is the item it resolves. A Proposal's blocked-by is shown as a flag and refuses nothing, as for items. Changing a Proposal's labels or links follows the Proposal's own rule: an MCP caller changes only a Proposal it created (`proposal.not-yours`), a person at the CLI any. A resolves link also needs the item to be the caller's own, because it decides when the item reads Done. Labels and links go with the Proposal when it is discarded or deleted. They are not in the Backlog export, which holds items.

## Consequences

- Issue records are project data a colleague receives, and they are left out of the Baseline digest so they move no digest.
- The rig can ask `issue list --found-during <ref> --open --json` to check that an expect-file reason cites an item that exists, is Open and is linked found-during; the gate itself comes later.
