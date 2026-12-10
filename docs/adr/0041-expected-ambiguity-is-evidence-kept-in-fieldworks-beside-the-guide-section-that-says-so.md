# 0041. Expected ambiguity is evidence kept in FieldWorks beside the Guide section that says so

**Status:** Partly superseded by [ADR 0044](0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md) (#1464): the per-word `role: expected` rows, `wordform expect` and `guide/evidence/*` are gone. Accepted, 2026-12-05. First slice (S1) of issue #1274; the shape follows the plan on #1275.

Some words legitimately have more than one reading, and a linguist's Grammar Guide section can say so. Motif now keeps that statement inside the FieldWorks project, next to the section it comes from, so a person can see it, edit it and carry it with the project, and an assistant can add to it without approving anything.

## Context

A word that parses more than one way is a problem for a gate and a fact for a grammar. A Guide section may explain why a form is meant to be ambiguous. Until now that explanation sat in prose, and the only machine-readable form was the command-line flag `--expect-gold-doubled`, which lives in a run, not in the project. FieldWorks is the source of truth for linguistic data (ADR 0003, ADR 0005); Motif's own store is ephemeral and can be rebuilt from the Baseline.

## Decisions

### D1. FieldWorks holds the evidence

An expected-ambiguity row is data in the project's Grammar Guide, never a row in Motif's store. A Motif store deleted and rebuilt from a recaptured Baseline lists exactly the same rows.

### D2. A batch is an evidence sub-item owned by the Guide section

Each staging batch is one evidence sub-item: an item owned by the Guide section it cites (a `CmCustomItem` when the section is one, otherwise a `CmPossibility`), with no abbreviation and a name that says what it holds. Its Discussion is one fenced `motif-evidence` block, one paragraph per line: `version`, `role` (`expected`), `by`, `class` (`agent` or `person`), `at` (UTC), `guides` (section GUIDs, the first owns the item), an optional `note` of at most 500 characters, and one `word: <form> | <wordform GUID or -> | <Reading ids or ->` line per word. The form, and each cited section, carry the `silfw://` link FieldWorks stores, so FieldWorks follows them and a deleted object shows as a broken link. The section's own prose is never touched.

Sub-items are never replaced or deleted by Motif. Send/Receive merges them by GUID, so two people staging on two clones both keep their batches. A word two batches name resolves to the newest batch (`at`, then the item's GUID); the older row stays, listed as superseded, until someone clears it. A clear is an in-place edit: `guide/evidence/removeWords` drops only the cleared word's `word:` line from the batch item and keeps the item's GUID, `by`, `class` and `at`. Deleting the item and writing a replacement with a new GUID is wrong under Send/Receive: when two clones clear different words of one batch both deletes hold and both replacements survive, each restoring the word the other cleared, and when one clone clears while the other edits the batch, Chorus keeps the edited item and the cleared word comes back. Emptying a batch does not delete the item: it stays with no `word:` lines, every read ignores it (no expectation), and a delete loses to any concurrent edit, so Motif never deletes an evidence item; a person may delete an empty one in FieldWorks. The item name carries no word count (`Evidence: expected`), because a count goes stale after concurrent clears; reads compute counts. The newest-batch rule above stays: re-staging a word with other sections or a note writes a new batch, and two clones may stage the same word.

A person who hand-edits a word's own line in FieldWorks while another clone clears that word keeps the edit after Send/Receive: Chorus reports an `EditedVsRemovedElementConflict` and the edit stands. This is accepted. It is the rule FLEx applies to its own edit-versus-remove, seen in the conformance two-clone run on #1418 (see the comments on #1410).

An evidence sub-item is not a Guide section. It is recognised by structure, not by prose: it is owned by another item, its name starts `Evidence: `, and its Discussion opens with the `motif-evidence` fence. All three must hold, so a section whose prose merely starts with the fence stays a section. The Guide readers (`guide list`, `guide show`, the sync check) skip evidence items, and section lookup never returns one. No Guide export reader exists today; when one is written it must use the same test.

Only `guide/evidence/create` and `guide/evidence/removeWords` may create or change an evidence item. The create operation carries the block as its `paragraphs` payload, so no generic write has to touch the item. Every other operation that resolves a target refuses an evidence item, or anything it owns, with "is Guide evidence"; that covers `text/setParagraphs`, name and abbreviation writes, unused-object deletes, custom-field writes, `guide/section/*` and the create's parent. A `text/setParagraphs` that opens a `motif-evidence` block on any other item is refused too, so a block cannot be forged by writing one onto a plain item. Typed verbs, `compose` and `compose-batch` all lower to those operations, so one guard covers every route. Each route has a test.

### D3. The index is derived, per Baseline, with no schema change

`wordform expect list` and `show` scan the current Baseline's Guide. No Motif table, column or cache holds the rows, so there is nothing to migrate and nothing to fall out of step.

### D4. guideRefs are required and must stand on a source

Every staged row cites at least one Guide section. Each must resolve (`evidence.guide-unresolved`), and the section must have a typed source: a link in its Discussion to an item of the "Guide Sources" list (`evidence.source-missing`). Evidence that rests on nothing a reviewer can check is refused. The commands that build typed sources belong to a later slice; this slice only detects them.

### D5. Agents stage, people promote; evidence is not approval

`wordform expect stage` and `clear` are Draft-class: an agent may call them, and they write ordinary Proposal operations (`guide/evidence/create`, `guide/evidence/removeWords`) that a person applies. Evidence records what a section says. It approves no word, and Approval (ADR 0004) is unchanged. The recorded `class` is the caller's class at staging, taken from the caller identity, never from an argument.

An agent may clear only rows whose recorded `by` is its own creator name (`evidence.not-yours`), the rule `proposal.not-yours` uses; a person may clear any row, and an agent never clears a `person` row. This is attribution, not authentication. A CLI call is a person's by decision (the owner's), and `MOTIF_AGENT` and `MOTIF_LANE` only name the creator: an agent at the CLI that names itself the same as another, or that sets neither (every unnamed agent is `cli:<os user>`), is treated as that name. Over MCP the server names the caller, so there the name holds. The rule keeps honest agents from clearing each other's rows by accident; it does not stop one that lies about its name, and Motif does not try to detect that. The `class`, `by` and `at` lines are plain text in the project, so a hand edit or a merge can change them, and a reader trusts what the block says. The `by` field is plain text attribution and is not proof of who staged a row. Nothing in S1 reads these rows for a gate; S3 will, and its gate must not treat `by` as evidence of authorship.

### D6. What this slice leaves alone

The Autonomous Trial gate (#1182) is untouched: an evidence Proposal gets no exemption from it in S1. Apply readiness does have one: `guide/evidence/create` and `guide/evidence/removeWords` are listed in `ProseOnlyProposalReadiness` (mapped to the Guide-sections field), like the other Guide-note kinds, so a person can Apply an evidence Proposal without a Trial Assessment. No other kind gains the exemption, and an agent's Apply stays governed by the Trial gate. A Reading list per row is part of the block but empty in S1; the later `--from-trial` slice fills it. `--expect-gold-doubled` stays until the gate reads these rows.

### D7. Every agent grammar change cites a Guide section

The D4 rule extends from evidence rows to every grammar change an agent stages (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`). `--guide <GDR-n>[,<GDR-n>...]` (MCP: the `guide` argument) is the call's default for every intent it stages; a compose or compose_batch row's own `guides` replaces that default for the row and never merges with it. Staging refuses an agent that cites none, or any caller that names a section that does not resolve, as `guide.cite-required`, with a `next` naming `--guide`. The default is carried as an ambient scope of the call, like the caller's identity, so the one staging path and the three direct routes (`add-set-gloss`, `add-delete-lexeme-form`, `promote-gloss`) enforce it without each request type carrying a field.

Each staged operation records `{"type":"guideRefs","by":"agent"|"person","sections":[<section GUIDs>]}` in its provenance. It is review metadata outside the digest, like a citation. A person may cite but need not, and a person's uncited change records nothing. Agent Apply is refused a Proposal holding an operation stamped `by: agent` with no section (`apply.agent-changes-uncited`), however it got there; this backstops a Proposal staged by an older build. There is no setting. Not covered: `put-pending-change`, Answers and `wordform expect`, which already requires `--guide`. Showing a person's uncited change as uncited in Guide search and Proposal review is left to #1279 and #1282.

## Consequences

- The Guide gains a new kind of child item that old Motif and other tools treat as an ordinary item; they show it under its section. Motif's own readers hide it.
- `list` and `show` stop at the 8 KB read budget: with no `--limit` a page holds the rows that fit and names its `--cursor`; `show` pages its superseded rows the same way.
- `list` and `show` read the Baseline, so a row staged in a Draft is invisible until applied and the Baseline recaptured.
- The two-clone Send/Receive merge is argued from FieldWorks' merge-by-GUID behaviour and still wants one test on two real clones.
