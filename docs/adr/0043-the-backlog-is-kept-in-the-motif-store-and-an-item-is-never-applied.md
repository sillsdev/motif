# 0043. The Backlog is kept in the Motif store, and an item is never applied

**Status:** Accepted, 2026-12-07; reaffirmed 2026-12-15 (owner): the store keeps and carries these items through upgrades until #1699 moves them into FieldWorks, so ADR 0046 does not remove them. Slices 1 and 1b of #1334. It departs from the default in [ADR 0037](0037-fieldworks-already-has-the-answer.md), which keeps project knowledge in FieldWorks, for the reason in D1.

A grammar lane needs a list of the changes it plans and the questions it has open, with the order, the blockers and the progress of each. Today that list is a file a lane edits by hand, and nothing checks that a reason in an expect file points at a real item.

## Decisions

### D1. The Backlog lives in the project's Motif store, not in a FieldWorks Notebook (superseded by [ADR 0047](0047-issues-and-epics-are-notebook-records-recognised-by-their-own-fields.md))

ADR 0037 asks whether FieldWorks already has the answer, and the Notebook is the nearest thing: a record with a title, text, a status and a hierarchy. It is the wrong place for this list. A Notebook record is project data a linguist reads and a send/receive carries to every colleague, so a lane's working list of planned grammar changes would appear in the project, and each edit would change the project's data and every digest taken from it. The Backlog is working state of the person or agent building the grammar, like a Draft. It is stored in the Motif store beside the Proposals (four tables: items, defined labels, the labels on items and Proposals, and links) and nothing in it writes the FieldWorks project.

### D2. An item is separate from a Proposal, as an issue is from a pull request

An item carries no operations and is never applied. It is Done when a Proposal that resolves it is applied; that is read when the item is shown, so Apply writes nothing to the Backlog. An item may also be closed by hand as Done, Answered (a question and its answer, optionally citing a Guide section) or Dropped (with a reason, optionally superseded by or merged into another item). A Draft or Proposed Proposal that resolves an open item is shown on it. A discarded Draft leaves no trace, and the item reads Open again.

### D3. Ids are permanent

Items are never deleted. The next id is one more than the highest ever issued, and an import keeps the ids it reads, so a closed item's id is never given to another and an expect-file reason may cite `BI-n`.

### D4. Links and the blocked flag

Link kinds are resolves (Proposal to item), blocked-by (an item or an engine issue reference, kept as text), found-during, follow-up-of, a Guide section, and needs-decision (a role and a question). Only blocked-by blocks, and a blocker that is an item stops blocking when it is closed. A needs-decision link never blocks the item, its parent or its roll-up; clearing it keeps the link with the recorded answer. Blocked-by links and parents may not form a loop.

### D5. Parents are items only

An item has at most one parent. Children are ordered, and a parent shows `n of m done`. A parent cannot be closed by hand while a child is open; a drop may cascade, and the cascade is written in one transaction. The rule binds the Backlog's own close: an item is also Done when a Proposal that resolves it is applied, and Apply writes nothing here, so it cannot refuse on an open child. That item reads Done with its open children still counted in its roll-up, and the roll-up is how to see them.

### D6. The store upgrade carries the Backlog

The tables are authored workflow data, so the schema step that adds them lists them as carried ([ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) D7). There is no migration: an older store simply holds no items. Export and import as JSON lines move a Backlog between stores.

### D7. A Draft or Proposal carries labels and links in the same tables

The label and link tables are keyed by an owner id, `BI-n` for an item and a Proposal's id for a Draft or Proposal, so labels and links on Proposals need no new table. A Proposal takes the link kinds that fit it: resolves (an item it closes as Done when applied), blocked-by, found-during, follow-up-of, a Guide section, and needs-decision. There is no part-of link on a Proposal: its place in a plan is the item it resolves. A Proposal's blocked-by is shown as a flag and refuses nothing, as for items. Changing a Proposal's labels or links follows the Proposal's own rule: an MCP caller changes only a Proposal it created (`proposal.not-yours`), a person at the CLI any. A resolves link also needs the item to be the caller's own, because it decides when the item reads Done. Labels and links go with the Proposal when it is discarded or deleted. They are not in the Backlog export, which holds items.

## Consequences

- No FieldWorks data changes, no digest moves, and a lane's list is private to the project's Motif store.
- The rig can ask `backlog list --found-during <ref> --open --json` to check that an expect-file reason cites an item that exists, is Open and is linked found-during; the gate itself comes later.
