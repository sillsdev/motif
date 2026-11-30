---
marp: true
theme: pitch
paginate: true
header: ''
title: Motif in Brief
description: What the Motif demonstration shows today, and how it carries SIL's parsing work toward FieldWorks
---

<!-- _class: cover -->
<!-- _paginate: false -->

# Motif in Brief

A working demonstration of tools for FieldWorks grammars, built on forty years of SIL parsing work.

<div class="scripts"><span lang="am">ቋንቋ</span><span lang="ar" dir="rtl">لغة</span><span lang="hi">भाषा</span><span lang="my">ဘာသာစကား</span><span lang="en">language</span></div>

###### SIL Global · HermitCrab, PanGloss and Motif · November 2026

---

<!-- _class: cols dense -->
<!-- header: Where this comes from -->

# Forty years toward this

A **grammar** describes how the words of a language are built. A **parser** runs it backwards: give it a word, and it tells you what the word is made of. SIL has been building both for decades.

![wide](figures/timeline.dc.html)

HermitCrab's maintainers continue its development today, with 5–10× speedups from algorithm work in SIL.Machine.

<div class="break"></div>

### Grammars being built now

FLExTrans helps draft Scripture in the Philippines and Peru. Parser workshops in Manila (2025) and Nairobi (2026) train linguists to build grammars for their own languages. Many more grammars sit in FieldWorks projects, some mature and many "getting there", built patiently over years.

> **Picking up the baton** Motif does not start over. It keeps every grammar already built, and tries out tools that help the people building them go further.

---

<!-- _class: cards -->
<!-- header: The need -->

# What builders meet as a grammar grows

The linguistics is sound. What gets harder as a grammar grows is everything around it.

- **Waiting** Some combinations of rules become expensive to search. On one Amharic grammar, 7,000 words take about half an hour, and one word in six hits a five-second limit. When re-parsing is slow, it happens less, and the grammar improves more slowly.
- **Seeing** A trace shows how one word was parsed. Nothing shows, across a whole text, where the time goes, which rules never fire, or which let in forms the language does not have.
- **Reaching** A finished grammar already does real work in FieldWorks and FLExTrans, and people publish with it. Paratext, word processors and keyboards cannot yet use it for back-translations or spelling.

![narrow](figures/seconds.dc.html)

> **What would help** Faster re-parsing, a clear view of what the grammar is doing, and a safe way to try a change and see whether it helped.

---

<!-- _class: cols dense -->
<!-- header: Motif today -->

# Motif: the Grammar Guide at the centre

**Motif** is a desktop and command-line demonstration for the FieldWorks project a team already uses. Invited testers have a Windows installer, with macOS and Linux previews. The window is being redone so that a person who is not a specialist can make progress; the design is in ADR 0001 and the window decisions of 30 November 2026.

### One path for a normal user

The **Grammar Guide**, a readable account of how the grammar works that lives in the FieldWorks project, becomes the centre. It says **what phenomenon to work on next**, shows **an example** from real text, and shows **whether the grammar now covers it**. Everything advanced sits behind one switch, **Diagnostics**.

![wide](figures/guide-centre.dc.html)

<div class="break"></div>

### Harvesting a corpus

A **Corpus** is running text collected for the project, with its source, licence and tokenisation recorded. It is not a **Text**, which is an interlinear document inside the FieldWorks project. `motif query corpus forms` runs filters over a corpus to find affixes and patterns, counts and samples the matches, and the Guide shows the same queries as tables. A **Trial** then tests a change on a copy, including corpus words that share a touched form, before anything is applied. These parts are built; choosing the next phenomenon from them through the Guide is the redone window.

### Where each part stands

- **Now.** PanGloss and its speed work; Proposals and Trials; the command-line and MCP tools; corpus queries; Why not.
- **Being redone.** The window.
- **Planned, not built.** LcmCrdt (a project kept in FW Lite's change history) and a Paratext 10 app.

---

<!-- _class: dense -->
<!-- header: How it works -->

# The grammar-improvement loop

The Guide says what to work on, corpus queries harvest the evidence, a Proposal is drafted by a person or an assistant, a Trial tests it, and a person reviews and applies it. Every grammar change follows this Proposal lifecycle.

![](diagrams/loop.svg)

<div class="trio">

**What the author needs** A good understanding of their language, and the judgement to say whether a proposed change is right.

**What makes it fast** Corpus queries that find the pattern; a parser that does less work per word; an assistant that reads traces so the author does not have to.

**What keeps it honest** The grammar is tuned, never the parser. Changes are tried on a copy; an agent cannot Apply. A person decides what lands.

</div>

---

<!-- _class: cards dense -->
<!-- header: Underneath the Guide -->

# Diagnostics, agents and the command line

Experts look underneath the Guide; agents use the same tools, under review.

- **Proposals** The single unit of change: Draft, Dry Run, Trial, Review, Apply. Each keeps its rationale and comments.
- **Trials and Parsimony** A Trial report has three levels and no verdict. Parsimony points to duplication and broad conditions; it is advisory, and a person's choice is a Ruling.
- **Speed and Why not** Speed by Rule shows which rules cost the parser most. Why not says why one word did not parse as expected, and names the first constraint that failed.
- **Agents** The command line, window and MCP tools share one catalogue. An assistant can draft, Dry Run, Trial and revise. It cannot Apply, and every call is logged.
- **The command line** The mature surface: queries, the Guide, Proposals and Trials, corpus ingestion, word dispositions, store backup and restore.
- **Settings** The optional file Handoff, which writes a package for an AI chat, now lives here.

> **Next proof** Try the whole path with pilot teams: does the Guide help a normal user make progress, and do Trials keep valid readings and avoid forbidden ones?

---

<!-- _class: cols dense -->
<!-- header: Underneath -->

# PanGloss underneath

**PanGloss** is a port of HermitCrab to Rust. It follows the same algorithms and shares their improvements, and it is what Motif runs.

### Faithful to HermitCrab

Grammar fixtures that trace the contours of the parser hold PanGloss to HermitCrab's answers. Where the two differ, the difference is written up and tracked. It reads FieldWorks projects directly. Documented differences and unsupported patterns remain visible; compatibility is checked, not assumed.

### Faster, never by guessing

Better algorithms are shared with HermitCrab and SIL.Machine. Motif pins PanGloss v0.35.x, whose recent releases cut parser work: on one Tamil grammar, 84.94% fewer instructions on a 24-word set (Windows) and 3.9 to 7.5 times fewer work steps (Linux). These are counts, not stopwatch times; on Swahili and Sena, Linux work steps rose slightly (1.6%, 0.6%) while Windows instruction counts fell slightly. [TODO(benchmark): one wall-clock headline figure.] Parallel batches spread words across several threads; Motif uses at most half the machine. Difficult single words can still dominate the wait.

<div class="break"></div>

### Measures across a whole word list

- **Timing** for every word, with runaway words stopped and reported
- **Statistics**: where the time goes, and which rules never fire
- **Grammar health**: structural problems and stored analyses lost to authored rules; unfinished checks are reported

### Native releases; more hosts ahead

![](figures/surfaces.dc.html)

> **Why a port** Every hour already spent on a FLEx grammar is kept, and every answer can be checked against the original.

<!--
Measured parallel-batch example: Motif 0.2.0-beta002 release notes record 300 Mbugwe words on a
20-processor Windows machine at 1,608 s before and 424 s after, with identical analyses.
One capped word still took 397 s. This is throughput evidence, not a general Rust-versus-C#
speedup or evidence that the 50× Phase 1 target has been met.
Source: docs/release-notes/0.2.0-beta002.md; commit e83791a74.
-->


---

<!-- _class: cols dense -->
<!-- header: Where it goes -->

# From demonstration to FieldWorks

Motif is not meant to be one more program to install. It is a demonstration where new ideas meet real grammars quickly, without putting a stable, widely used FieldWorks at risk. What works goes home to FieldWorks.

### Phase 1: into FieldWorks

- PanGloss as a parser FieldWorks can call
- The Grammar Guide and corpus queries
- Proposals, with a Dry Run and a Trial first
- Diagnostics: Why not, Speed by Rule, Parsimony

Motif is built on .NET 10 and Avalonia, the same move FieldWorks' own interface work is making, so a later merge is a move, not a rewrite.

<div class="break"></div>

![](figures/nursery.dc.html)

### Phase 2: perhaps its own app

Learning from parallel texts and harvesting words statistically needs large bodies of outside text that do not belong in a FieldWorks project. Whether that lives in FieldWorks or in a companion app is still open.

### Beyond FieldWorks

Once grammars are fast and easy to build, they can work in **Paratext**, for back-translations and spelling checks, and later in keyboards, browsers and word processors. The longer paper, *A Working Grammar for Every Language*, sets out that path.

---

<!-- _class: cols -->
<!-- header: Next -->

# What we would like to do next

1. **Plan together** with the FieldWorks and HermitCrab maintainers, so speedups and tools flow both ways.
2. **Choose pilot teams**: five to ten translation projects with a FieldWorks lexicon, interlinear texts and a grammar under way.
3. **Publish a baseline** of today's parse speed and Text Coverage on their data.
4. **Prove the loop with pilot teams**, from the assistant's advice to a checked Proposal and a person's Apply.
5. **Bring it home**: move what Motif has demonstrated into FieldWorks.

<div class="break"></div>

### With thanks

This work stands on that of David Weber, Andy Black, Stephen McConnel, Evan Antworth, Mike Maxwell, Gary Simons, Damien Daspit, John Maxwell and Ron Lockwood, and on every linguist who has built a grammar in FieldWorks.

![](figures/baton.dc.html)

> > **The invitation** Help carry forty years of SIL's parsing work the rest of the way: into FieldWorks first, then to every translation team, and one day to every language community.
