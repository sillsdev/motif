# 0041. Expected ambiguity is evidence kept in FieldWorks beside the Guide section that says so

**Status:** Accepted, 2026-12-05. First slice (S1) of issue #1274; the shape follows the plan on #1275.

Some words legitimately have more than one reading, and a linguist's Grammar Guide section can say so. Motif now keeps that statement inside the FieldWorks project, next to the section it comes from, so a person can see it, edit it and carry it with the project, and an assistant can add to it without approving anything.

## Context

A word that parses more than one way is a problem for a gate and a fact for a grammar. A Guide section may explain why a form is meant to be ambiguous. Until now that explanation sat in prose, and the only machine-readable form was the command-line flag `--expect-gold-doubled`, which lives in a run, not in the project. FieldWorks is the source of truth for linguistic data (ADR 0003, ADR 0005); Motif's own store is ephemeral and can be rebuilt from the Baseline.

## Decisions

### D1. FieldWorks holds the evidence

An expected-ambiguity row is data in the project's Grammar Guide, never a row in Motif's store. A Motif store deleted and rebuilt from a recaptured Baseline lists exactly the same rows.

### D2. A batch is an evidence sub-item owned by the Guide section

Each staging batch is one evidence sub-item: an item owned by the Guide section it cites (a `CmCustomItem` when the section is one, otherwise a `CmPossibility`), with no abbreviation and a name that says what it holds. Its Discussion is one fenced `motif-evidence` block, one paragraph per line: `version`, `role` (`expected`), `by`, `class` (`agent` or `person`), `at` (UTC), `guides` (section GUIDs, the first owns the item), an optional `note` of at most 500 characters, and one `word: <form> | <wordform GUID or -> | <Reading ids or ->` line per word. The form, and each cited section, carry the `silfw://` link FieldWorks stores, so FieldWorks follows them and a deleted object shows as a broken link. The section's own prose is never touched.

Sub-items are append-only. Send/Receive merges them by GUID, so two people staging on two clones both keep their batches. A word two batches name resolves to the newest batch (`at`, then the item's GUID); the older row stays, listed as superseded, until someone clears it. Nothing is edited in place: a clear deletes the batch and writes a new one that holds the words that remain, with the original `by`, `class` and `at`.

An evidence sub-item is not a Guide section. The Guide readers (`guide list`, `guide show`, the sync check, export) skip any item whose Discussion opens with the `motif-evidence` fence, and section lookup never returns one.

### D3. The index is derived, per Baseline, with no schema change

`wordform expect list` and `show` scan the current Baseline's Guide. No Motif table, column or cache holds the rows, so there is nothing to migrate and nothing to fall out of step.

### D4. guideRefs are required and must stand on a source

Every staged row cites at least one Guide section. Each must resolve (`evidence.guide-unresolved`), and the section must have a typed source: a link in its Discussion to an item of the "Guide Sources" list (`evidence.source-missing`). Evidence that rests on nothing a reviewer can check is refused. The commands that build typed sources belong to a later slice; this slice only detects them.

### D5. Agents stage, people promote; evidence is not approval

`wordform expect stage` and `clear` are Draft-class: an agent may call them, and they write ordinary Proposal operations (`guide/evidence/create`, `guide/evidence/delete`, then `text/setParagraphs`) that a person applies. An agent may clear only rows it staged itself (`evidence.not-yours`); a person may clear any. Evidence records what a section says. It approves no word, and Approval (ADR 0004) is unchanged. The recorded `class` is the caller's class at staging, taken from the caller identity, never from an argument.

### D6. What this slice leaves alone

The Autonomous Trial gate (#1182) is untouched: an evidence Proposal gets no exemption from it in S1. A Reading list per row is part of the block but empty in S1; the later `--from-trial` slice fills it. `--expect-gold-doubled` stays until the gate reads these rows.

## Consequences

- The Guide gains a new kind of child item that old Motif and other tools treat as an ordinary item; they show it under its section. Motif's own readers hide it.
- `list` and `show` read the Baseline, so a row staged in a Draft is invisible until applied and the Baseline recaptured.
- The two-clone Send/Receive merge is argued from FieldWorks' merge-by-GUID behaviour and still wants one test on two real clones.
