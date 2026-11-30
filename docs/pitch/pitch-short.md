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

**A grammar is software for a language.** Once it is fast, easy to build and runs everywhere, every tool that handles text in that language gets better at once.

<div class="scripts"><span lang="am">ቋንቋ</span><span lang="ar" dir="rtl">لغة</span><span lang="hi">भाषा</span><span lang="my">ဘာသာစကား</span><span lang="en">language</span></div>

###### For FieldWorks grammar builders, Bible translation first · SIL Global · HermitCrab, PanGloss and Motif · November 2026

---

<!-- _class: cards -->
<!-- header: The need -->

# Why grammars stall

A **grammar** describes how the words of a language are built; a **parser** runs it backwards. SIL has built both for forty years, from AMPLE and PC-KIMMO to HermitCrab in FieldWorks, and FLExTrans and parser workshops in Manila (2025) and Nairobi (2026) carry that work on.

- **They get slow as they grow** Some combinations of rules become expensive to search. On one Amharic grammar, 7,000 words take about half an hour, and one word in six hits a five-second limit. When re-parsing is slow, it happens less, and the grammar improves more slowly.
- **People work one word at a time** A trace shows how one word was parsed. Nothing shows what recurs across a whole text, or which pattern the grammar misses next.
- **The evidence is hidden in traces** Which rules cost the most, which never fire and which let in forms the language does not have are all buried in the trace, and reading it takes years of experience.

![narrow](figures/seconds.dc.html)

> **What would help** Faster re-parsing, a clear next step, and a safe way to try a change and see whether it helped.

---

<!-- _class: cols dense -->
<!-- header: Motif today -->

# The Grammar Guide is the centre

**Motif** is a desktop and command-line demonstration for the FieldWorks project a team already uses. Invited testers have a Windows installer, with macOS and Linux previews.

The window is being redone so that a person who is not a specialist can make progress. The **Grammar Guide**, a readable account of how the grammar works that lives in the FieldWorks project, becomes the centre ([ADR 0001](https://github.com/sillsdev/motif/blob/main/docs/adr/0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md) and the window decisions of 30 November 2026).

<div class="break"></div>

The Guide shows three things:

1. **What is next.** The phenomenon to work on.
2. **An example.** A real word from the corpus, with its gloss.
3. **Whether the grammar now handles it.** Covered or not yet, out of how many.

> **Diagnostics is behind a switch** Everything advanced sits there, off by default. This is the target layout, not today's window.

![wide](figures/guide-centre.dc.html)

---

<!-- _class: cols dense -->
<!-- header: Motif today -->

# Harvest a corpus

- A **Text** is an interlinear document inside the FieldWorks project, with analyses people approved.
- A **Corpus** is running text collected for the project, with its source, licence and tokenisation recorded. It stays outside the FieldWorks project, and each of its word types is unapproved until it has a Disposition.

`motif query corpus forms` runs one query over a whole corpus. The Guide shows the same queries as tables, and `guide check` (Autonomous mode) reruns them.

<div class="break"></div>

### One example: Swahili words containing -ana

```
motif query --corpus words.txt forms \
  where 'form ~ ".*ana"' \
  --group-by parse.state --grammar swh.fwdata
```

| parse.state | word types |
|---|---|
| parsed | 198 |
| none | 26 |

224 of 3,000 word types match. Adding `parse.state = none` and `--sample 3` lists three of the 26 unparsed ones, to read as candidates for the next rule. Run on 30 November 2026.

---

<!-- _class: dense -->
<!-- header: How it works -->

# Trial before Apply

The Guide says what to work on, corpus queries harvest the evidence, a Proposal is drafted by a person or an assistant, a Trial tests it on a copy, and a person reviews and applies it.

![](diagrams/loop.svg)

<div class="trio">

**One Trial, one outcome** On 28 November 2026 an agent tried a Tamil Proposal on a copy of the whole corpus (89,584 word types): 403 more words parsed, none lost. It was then applied.

**What a Trial gives** A report in three levels (summary, failures, full) with no verdict, so a person reads the counts. It includes corpus words that share a form the change touches (`trial --siblings`).

**What keeps it honest** The grammar is tuned, never the parser. Changes are tried on a copy, and a person decides what lands.

</div>

---

<!-- _class: cards dense -->
<!-- header: Underneath the Guide -->

# Experts and agents

Experts look underneath the Guide, and agents use the same tools under review.

- **Diagnostics** Ask why a word does not parse as expected (`why-not`, command line and agents), or read the trace of the analysis it got (the Why This Analysis? fold, under Diagnostics). The redesign folds both into a **Try a Word** panel, reachable from any word and outside Diagnostics. Speed by Rule shows which rules cost the parser most. Parsimony points to duplication and broad conditions; it is advisory, and a person's choice is a Ruling.
- **Agents** The command line, window and MCP tools share one catalogue ([ADR 0018](https://github.com/sillsdev/motif/blob/main/docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md)). An assistant can draft, Dry Run, Trial and revise. It cannot Apply, and every call is logged. An opt-in Autonomous mode exists for experiments: it can Apply only with a green declared Gate and a message, and never with `--force`.
- **The command line is the mature surface** Queries, the Guide, Proposals and Trials, corpus ingestion, word dispositions, and store backup and restore.

> **Stress-tested by agents** In November 2026 agents ran this loop on Tamil, Cebuano and Swahili grammars. The records of the Tamil and Swahili work hold 41 findings from 26 to 30 November; 23 name a Motif or PanGloss issue, and 7 of those are fixed.

> **Next proof** Try the whole path with pilot teams: does the Guide help a normal user make progress, and do Trials keep valid readings and avoid forbidden ones?

---

<!-- _class: cols dense -->
<!-- header: Underneath -->

# PanGloss underneath

**PanGloss** is a port of HermitCrab to Rust. It follows the same algorithms and is what Motif runs.

### Faster, never by guessing

Measured on 30 November 2026, on one thread of a loaded machine, on the same words: PanGloss v0.35.7 parses **2.2 to 2.5 times** as many words per second as v0.12.2 (Cebuano, Swahili, Tamil), and **27 times** as many as HermitCrab (Nov 2026 development build) on Tamil. HermitCrab was compared on Tamil only: FieldWorks cannot export the Swahili project for it, and it stalled on Cebuano. Both engines ran single-threaded. The ratios are medians of five runs and approximate.

### Checked against HermitCrab

Grammar fixtures hold PanGloss to HermitCrab's answers. Where the two differ, the difference is documented and tracked. It reads FieldWorks projects directly.

<div class="break"></div>

### Measures across a whole word list

- **Timing** for every word, with runaway words stopped and reported
- **Statistics**: where the time goes, and which rules never fire
- **Grammar health**: structural problems and stored analyses lost to authored rules

### Native releases; more hosts ahead

![](figures/surfaces.dc.html)

> **Why a port** Every hour already spent on a FLEx grammar is kept, and every answer can be checked against the original.

<!--
Measured parallel-batch example: Motif 0.2.0-beta002 release notes record 300 Mbugwe words on a
20-processor Windows machine at 1,608 s before and 424 s after, with identical analyses.
Source: docs/release-notes/0.2.0-beta002.md; commit e83791a74.
Speed ratios: PanGloss v0.35.7 vs v0.12.2 and HermitCrab (sillsdev/machine 277435b6), 2026-11-30,
3,000 Tamil, 3,000 Swahili and 1,000 Cebuano random word types, medians of 5 interleaved runs.
-->

---

<!-- _class: axes dense -->
<!-- header: Where it stands -->

# Where it stands

| | Now | Being redone | Planned |
|---|---|---|---|
| **Engine** | PanGloss v0.35.x, checked against HermitCrab | Faster again as shared algorithms land | PanGloss 2.0, compiled grammars (Phase 2) |
| **Tools** | Proposals, Dry Runs and Trials; corpus queries; `why-not`; command-line and MCP tools | The window, with the Guide at the centre and a Try a Word panel | Automated proposals and statistical lexicon harvesting (Phase 2) |
| **Reach** | FieldWorks `.fwdata` projects | What works moves into FieldWorks | **LcmCrdt**, a project kept in FW Lite's change history; a **Paratext 10 app** |

Motif is not meant to be one more program to install. What works goes home to FieldWorks: PanGloss as a parser FieldWorks can call, the Grammar Guide and corpus queries, and Proposals with a Dry Run and a Trial first. Motif is built on .NET 10 and Avalonia, like FieldWorks' own interface work, so a later merge is a move, not a rewrite. In **Paratext**, a real grammar can drive back-translations and spelling checks; the Paratext 10 app is planned, not built.

![](figures/nursery.dc.html)

---

<!-- _class: cols -->
<!-- header: Next -->

# The ask, and thanks

1. **Pilot teams.** Five to ten translation projects with a FieldWorks lexicon, interlinear texts and a grammar under way.
2. **FieldWorks integration.** Plan with the FieldWorks and HermitCrab maintainers, so speedups and tools flow both ways, and move what Motif has shown into FieldWorks.
3. **Partners.** Publish a baseline of parse speed and Text Coverage on pilot data, and prove the loop together, from assistant advice to a checked Proposal and a person's Apply.

<div class="break"></div>

### With thanks

This work stands on that of David Weber, Andy Black, Stephen McConnel, Evan Antworth, Mike Maxwell, Gary Simons, Damien Daspit, John Maxwell and Ron Lockwood, and on every linguist who has built a grammar in FieldWorks.

![](figures/baton.dc.html)

> > **The invitation** Help carry forty years of SIL's parsing work the rest of the way: into FieldWorks first, then to every translation team, and one day to every language community.
