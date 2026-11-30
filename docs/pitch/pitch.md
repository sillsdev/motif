---
marp: true
theme: pitch
paginate: true
header: ''
title: A Working Grammar for Every Language
description: HermitCrab, PanGloss and Motif — carrying forty years of SIL parsing work the rest of the way
---

<!-- _class: cover -->
<!-- _paginate: false -->

# A Working Grammar for Every Language

Carrying forty years of SIL's parsing work into the hands of every translation team, and beyond.

<div class="scripts"><span lang="am">ቋንቋ</span><span lang="ar" dir="rtl">لغة</span><span lang="hi">भाषा</span><span lang="my">ဘာသာစကား</span><span lang="en">language</span></div>

###### SIL Global · HermitCrab, PanGloss and Motif · November 2026

---

<!-- _class: toc -->
<!-- _paginate: false -->

# Contents

1. Introduction *3*
2. Groundwork and the next step *5*
3. If all five moved forward *10*
4. Phase 1: Bible translation *15*
5. Phase 2: Every language community *28*
6. Risks, costs and next steps *35*
7. Glossary and sources *39*

---

<!-- _class: cols -->

# Introduction

A **grammar**, in the sense this paper uses, is a description of how the words of a language are built: its roots, its prefixes and suffixes, the order they come in, and the sound changes that happen when they meet. A **parser** runs that description backwards. Give it a word, and it tells you what the word is made of and what each piece means.

SIL has worked toward this for nearly forty years, from AMPLE and PC-KIMMO to Mike Maxwell's **HermitCrab**, which Damien Daspit built into FieldWorks and which John Maxwell and others continue to develop. It can model nearly any language on earth, and grammars are being built on it now, in FLExTrans projects and in parser workshops from Manila to Nairobi.

What those grammars need next is tooling that keeps pace as they grow: faster re-parsing, a clear view of what the grammar is doing, and ways to put a finished grammar to work beyond FieldWorks. This paper sets out a two-phase plan to provide it, building on HermitCrab rather than beside it.

![](figures/tools.dc.html)

<div class="break"></div>

**What you'll find here:**

- Forty years of groundwork, and the five things that decide how far a grammar reaches
- **Phase 1**, built for Bible translation inside SIL, which serves translation from day one. Chapter 3 follows a user through Motif: the Grammar Guide at the centre, harvesting a corpus, the improvement loop and Trials, Diagnostics and agents, PanGloss, Paratext, and the path into FieldWorks
- **Phase 2**, built for every language community, which needs partners

**Who this is for:** SIL leadership deciding whether to fund Phase 1; language technology and Bible translation leaders who would deploy it; the FieldWorks and HermitCrab teams it builds on; and prospective partners for Phase 2.

**Two ways to read this**
In a hurry? Read the next page, then Chapter 3 (*Phase 1*) and Chapter 5 (*Risks, costs and next steps*). A shorter companion, *Motif in Brief*, covers the same demonstration in nine pages.

> **The one idea** A grammar is software for a language. Once it is fast, easy to build and runs everywhere, every tool that handles text in that language gets better at once.

---

<!-- _class: axes -->
<!-- _header: 'In one page' -->

# The pitch in one page

| | Today | Phase 1 — Bible translation | Phase 2 — Every language community |
|---|---|---|---|
| **Speed** | Slows as a grammar grows: minutes to hours for a text | **50× faster (target)**, with a measured 27× over HermitCrab (Nov 2026 development build) on Tamil: algorithm improvements shared with HermitCrab in SIL.Machine, plus what Rust adds: careful memory use and every processor core | **Near-instant, as fast as typing (goal, to be proven)**: grammars compiled into a much faster form |
| **Easy to build** | A trace per word; needs specialist support and years | **Grammar Guide, corpus harvesting, Trials, AI consultant**, with statistics, timing and grammar-health diagnostics, in FieldWorks | AI proposes grammar changes; statistical harvesting of the lexicon |
| **Deployment** | FieldWorks and FLExTrans, where people already publish | **FieldWorks** and **Paratext**: back-translations and spelling checks where translators work | Firefox, LibreOffice, Wikipedia, Keyman prediction, literacy apps |
| **Languages using it** | A committed few, many more in progress | **Hundreds**: a clear win for every Bible translation project | A **shared library** of grammars anyone can use |
| **Completeness** | Scripture first, where today's incentive lies | Scripture first | Grammar coverage checks and report cards for news, health, literacy and school |

> > **The invitation** Fund Phase 1 as a Bible translation tool, built together with the FieldWorks and HermitCrab teams. It is justified on that use alone. Treat Phase 2 as the long-term hope, and start the partner conversations now, because it needs them.

---

<!-- _class: chapter c1 -->
<!-- header: Chapter 1 -->
<!-- _paginate: false -->

![](art/chapter-1.svg)

###### Chapter 1

# Groundwork and the next step

---

<!-- _class: cols -->

# What a grammar can do

## What a parser does

In much of the world a single word is a whole sentence. The Swahili word *hawatanipenda* means "they will not love me":

<div class="word"><span><b>ha</b><i>not</i></span><span><b>wa</b><i>they</i></span><span><b>ta</b><i>will</i></span><span><b>ni</b><i>me</i></span><span class="root"><b>pend</b><i>love</i></span><span><b>a</b><i>(ending)</i></span></div>

A verb can have thousands of forms; one study counts 2,253 possible forms of a single Finnish noun. A word list cannot hold them all, so spell checkers for these languages flag correct words and miss wrong ones. A parser knows the pieces and the rules, and works out any word from them.

## HermitCrab

HermitCrab is SIL's rule-based morphological parser. It models what linguists describe: roots and affixes, templates of slots, and sound changes at the boundaries. It ships in **FieldWorks Language Explorer (FLEx)** alongside the older XAMPLE parser, and **FLExTrans** builds machine translation on FLEx grammars. In principle it can parse nearly every word in every language. The work of this paper is helping it do so in practice.

<div class="break"></div>

## Why a grammar is worth having

A working grammar is not an end in itself. It is an engine that other tools switch on:

- **Spell checking** that understands words it has never seen
- **Word prediction** on phone keyboards, which matters most where typing is hardest
- **Glossing and back-translation**, so a consultant can read a draft they don't speak
- **Search** that finds every form of a word, not just the one typed
- **AI**, which is weakest exactly where text is scarce, and gains most from structured knowledge of a language

![](figures/forms.dc.html)

> **The opportunity** Every one of these tools depends on the same thing: a working grammar. For most of the world's languages that grammar is still being built, or not yet begun.

---

<!-- _class: cols dense -->

# Forty years of groundwork

Every grammar in FieldWorks today stands on work that began in the 1980s: David Weber, Andy Black and Stephen McConnel's AMPLE; Evan Antworth's PC-KIMMO; Mike Maxwell's Hermit Crab; the FLEx parsing Andy Black and Gary Simons described; the HermitCrab Damien Daspit built into FieldWorks; Ron Lockwood's FLExTrans; and HermitCrab's continuing life in SIL.Machine with Damien Daspit and John Maxwell.

![wide](figures/timeline.dc.html)

### Grammars being built now

- **FLExTrans** helps draft Scripture for language communities in the Philippines and Peru.
- **Parser workshops** train linguists to build grammars for their own languages: Manila in 2025, Nairobi in 2026.
- **Many more grammars** sit in FieldWorks projects at every stage. A few are mature; many are "getting there", built patiently over years.

<div class="break"></div>

### Work continuing today

HermitCrab's maintainers are making it faster. Algorithm work in SIL.Machine is delivering 5–10× speedups, which PanGloss shares, and FieldWorks can now limit runaway parses and parse only the words that still need an analysis.

> **Picking up the baton** This paper does not propose starting over. It proposes carrying this work the rest of the way: keeping every grammar already built, and giving the people building them tools that keep pace as their grammars grow.

---

<!-- _class: cards dense -->

# Where grammar-building stands

Five things decide how far a grammar can reach. Today's tools have carried grammars a long way on each; the next step on each is within reach.

- **1 · Speed** As a grammar grows, some combinations of rules become expensive to search. On one Amharic grammar a list of 7,000 words takes about half an hour, and one word in six hits a five-second limit. When re-parsing is slow it happens less often, and the grammar improves more slowly.
- **2 · Easy to build** A trace shows how the parser handled one word, but nothing shows, across a whole text, where the time goes or which rules never fire. Building a grammar still takes specialist support and patient years.
- **3 · Deployment** Grammars already do real work in FieldWorks and FLExTrans, and people publish with them. The aim is to broaden that: the other places people type, read and publish, from Paratext to word processors, browsers and keyboards, cannot yet use them.
- **4 · Languages using it** A committed community of grammar builders, a handful of mature grammars and many more in progress. Ethnologue counts 7,159 living languages.
- **5 · Completeness** Nothing limits a grammar to one kind of text, but today's main incentive is Bible translation, so most grammars are built and tested on Scripture rather than the everyday language of news, health or school. That is a present reality, not SIL's hope.

> **Why this matters** Faster parsing makes grammars easier to build; more languages encourage wider use; wider use gives a reason to make grammars complete. **Move one and the others start to move.**

![narrow](figures/reinforce.dc.html)

---

<!-- _class: cols -->

# The foundation is sound; the next step is tooling

HermitCrab's model of language is sound, and decades of grammars show it. What grammar builders need next lies in the engineering and tooling around it, which is exactly the part that has become cheaper to build.

### Slow in places because of how much it explores

To be sure of every answer, a parser considers many ways a word *could* have been built, and as a grammar grows much of that is wasted. HermitCrab's maintainers are already skipping it without changing an answer, with 5–10× speedups in SIL.Machine.

### Hard to build because so much is hidden

A trace shows the parser's reasoning for one word. What is missing is the view across a whole text: which rules are expensive, which never fire, which let in forms the language does not have. Without it, improving a grammar relies on long experience reading traces.

### Tested by agents, November 2026

Agents used Motif on Tamil, Cebuano and Swahili grammars. One Tamil Proposal, tried across the whole corpus first, gained 403 of 89,584 word types and lost none; the 41 findings logged in the Tamil and Swahili work from 26 to 30 November are being fixed upstream (see Sources).

<div class="break"></div>

![](figures/search.dc.html)


### In FieldWorks because of its runtime

HermitCrab is a C# library that runs inside FieldWorks, reading FieldWorks' own data. That is the right home for building a grammar, but Paratext, a browser or a keyboard app cannot load it.

### Few languages, and Scripture first, because of the other three

A grammar is a long commitment, and today it pays back mainly in Bible translation. FieldWorks serves more than 1,300 language communities; far fewer have taken a grammar to the point where the parser does daily work.

> **What changed** Three things. HermitCrab's maintainers have shown how much speed better algorithms can find. **PanGloss**, a faithful port of HermitCrab that runs anywhere, is under way. And AI tools have made this kind of software cheaper to build, and can help a linguist read a trace and propose a fix. **What remains is careful work, and it can now be done faster than before.**

---

<!-- _class: chapter c2 -->
<!-- header: Chapter 2 -->
<!-- _paginate: false -->

![](art/chapter-2.svg)

###### Chapter 2

# If all five moved forward

---

<!-- _class: cards -->

# If all five moved forward

- **1 · Near-instant** The goal, still to be proven: parsing as fast as typing, so a whole Bible re-parses in about the time it takes to save, and a keyboard can analyse each word as it is typed.
- **2 · Weeks, not years** Someone who knows their language well can make steady progress on a grammar in weeks, with statistics, progress bars and an AI assistant that explains what went wrong.
- **3 · Everywhere** In Paratext, Firefox and LibreOffice, on language-analysis websites, in spelling prediction and correction, and in instant back-translations for people and for AI.
- **4 · Every language** Every language community that wants a working grammar can have one.
- **5 · Full content** Grammars that handle news, health information, literacy materials and primary school textbooks, not only Scripture.

![narrow](figures/flourishing.dc.html)

> > **The picture** A grammar becomes a gift a community gives to every tool that serves its language: built once, maintained by that community, and used wherever the language is written.

---

<!-- _class: cols -->

# A day in that world

### A translator in Paratext

She finishes a draft of Mark 4. Before she saves, every word has been parsed. Three are flagged: two are typos, one is a new word the grammar has not seen. A literal back-translation appears beside her text, word by word, for the consultant who arrives next month and does not speak the language.

### A primary school teacher

A teacher prepares a reading book on the class laptop. LibreOffice underlines words that are misspelled, and not the correct ones that happen to be long. His pupils practise spelling on a phone app built from the same grammar.

![](figures/interlinear.dc.html)

<div class="break"></div>

### A Wikipedia editor

An editor writes a health article in her own language. The browser suggests corrections, and the keyboard predicts the next word from forms it has never seen, because it builds them from their parts.

### An AI system

A translation model working in a low-resource language asks the grammar what an unfamiliar word means, and gets its root and a gloss for each piece. The model's weakest languages now come with a precise, human-checked description.

> **Within reach** Each scenario uses tools that exist today: Paratext, LibreOffice, Firefox, Keyman, Wikipedia. What is missing is a fast, portable grammar for them to call.

---

<!-- _class: cols dense -->

# Why now

### The foundation exists

HermitCrab, and the grammars built with it over years, give a proven model and real data to work from. Its maintainers are making it faster.

### The engine exists

**PanGloss** ports HermitCrab to Rust, sharing algorithm improvements and checking behavior against grammar fixtures. Rust adds careful memory use, parallel word batches and a portable engine; broader host deployment remains ahead.

### A working demonstration exists

**Motif** shows the Grammar Guide, corpus harvesting and Trials, and where the time goes. In November 2026 agents stress-tested it on Tamil, Cebuano and Swahili grammars. Invited testers have a Windows installer and macOS and Linux previews. It remains a demonstration where ideas meet real grammars before moving into FieldWorks.

![](figures/stack.dc.html)

<div class="break"></div>

### The data exists

Translation work is in progress in 4,457 languages, and many teams keep lexicons and interlinear texts in FieldWorks: much of a grammar's raw material.

### Building software has become cheaper

PanGloss and Motif were begun in the summer of 2026 by a small team working with AI coding agents. The constraint is no longer engineering capacity but deciding what to build, with the people who know these grammars best.

### AI makes grammar-building more accessible

An assistant can explain a parser trace and propose a fix. Motif ships an AI consultant, the `linguistic-consultant` skill in its plugin, with a starter morphology interview that gathers evidence from the person who knows the language, one question at a time. Agents draft supported changes, try them on a copy, inspect the differences and revise. Apply is a person's action; in Autonomous mode an AI may Apply only with a green declared Gate and a message, and never with `--force`.

> **Phase 1 serves translation from day one** Bible translation already needs faster checking, back-translations and consistent spelling. Everything Phase 2 needs is built on the same foundation.

---

<!-- _class: cards2 dense -->

# Two phases

- **Phase 1 · Usable for Bible translation within SIL** Built with Bible translation in mind, so its value is easy to judge, and delivered through SIL's own software: FieldWorks, where grammars are built, and Paratext, where translators work. PanGloss makes grammars faster; the tools demonstrated in Motif make them easier to build. **Justified by what it gives translation.**
- **Phase 2 · Usable for the flourishing of all language communities** Grammars leave the translation office: into browsers, word processors, keyboards, encyclopedias, literacy apps and a shared library of grammars. Grammar coverage expands from Scripture to everyday language. Its work over large bodies of parallel text may live in a companion app rather than in FieldWorks. **Needs external partners, if only for broader acceptance.**

![narrow](diagrams/axes.svg)

> **How the phases connect** Phase 2 needs no new theory, only more reach. Every Phase 1 grammar is a Phase 2 grammar waiting to be published, and every Phase 1 tool is the foundation Phase 2 extends.

---

<!-- _class: chapter c3 -->
<!-- header: Chapter 3 -->
<!-- _paginate: false -->

![](art/chapter-3.svg)

###### Chapter 3

# Phase 1: Bible translation

---

<!-- _class: axes -->

# Phase 1 at a glance

Usable for Bible translation within SIL.

| | Today | Phase 1 | How |
|---|---|---|---|
| **Speed** | Slows as a grammar grows | **50× faster (target)**; measured 27× over HermitCrab (Nov 2026 development build) on Tamil | Shared HermitCrab and SIL.Machine algorithms, plus Rust memory use and parallel word batches |
| **Easy to build** | A trace per word; specialist support and years | **Grammar Guide, corpus harvesting, Trials, AI consultant** | Motif demonstrates them on real grammars, and they move into FieldWorks; PanGloss measures |
| **Deployment** | FieldWorks and FLExTrans | **FieldWorks and Paratext**: faster parsing where grammars are built; back-translations and spelling detection where translators work | PanGloss runs as a single native program or library, with no FieldWorks dependency |
| **Languages** | A committed few, many in progress | **Hundreds (goal)** | A clear win for any translation team that already has a FieldWorks lexicon |
| **Completeness** | Scripture first, where today's incentive lies | Scripture | By design: Phase 1 stays focused on the use that justifies it; nothing stops a team going wider |

> **Phase 2 waits** Broader deployment, a public grammar library and near-instant compiled parsing. Phase 1 stays focused on Bible translation, so it is quick to judge.

![narrow](figures/phase1-path.dc.html)

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · Motif -->

# Motif: the Grammar Guide at the centre

**Motif** is a demonstration, not a finished product. It is a desktop application and a command-line tool with the same abilities, working on the FieldWorks project a team already uses. It shows on real grammars what these tools could be, so the ones that prove themselves can move into FieldWorks.

### One path for a normal user

The window is being redone so that a person who is not a specialist can make progress. The **Grammar Guide**, a readable account of how the grammar works that lives in the FieldWorks project, becomes the centre. The design is set out in [ADR 0001](https://github.com/sillsdev/motif/blob/main/docs/adr/0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md), ADR 0005 and the window decisions of 30 November 2026.

1. The Guide says **what phenomenon to work on next**.
2. It shows **an example** from real text.
3. After a change, it shows **whether the grammar now covers it**.

Everything advanced sits behind one switch, **Diagnostics**, off by default.

![wide](figures/guide-centre.dc.html)

<div class="break"></div>

### Where each part stands

- **Now.** The engine (PanGloss, pinned at v0.35.x) and its speed work; Proposals and Trials; the command-line and MCP tools; corpus ingestion and corpus queries; the Guide's query blocks; `why-not` on the command line and for agents.
- **Being redone.** The window, including a **Try a Word** panel. Today it has Progress, Texts, Words, Grammar Guide and Proposals pages and a Diagnostics switch; the Guide-centred layout above is the target.
- **Planned, not built.** **LcmCrdt**: keeping a project in FW Lite's change history as well as a `.fwdata` file (ADR 0026, still Proposed). A **Paratext 10 app**, *motif-Bible*: an interlinearizer with a small Guide panel and one proposed grammar update at a time (ADR 0025).

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · Motif -->

# Harvesting a corpus

Progress at scale does not come one word at a time. It comes from asking a body of real text what recurs, which affixes are in use and which phenomenon the grammar misses next.

### A corpus is not a Text

- A **Text** is an interlinear document in the FieldWorks project, with analyses people have approved.
- A **Corpus** is running text collected for the project: its documents in order, with repetitions, source, licence and tokenisation recorded. Its files stay outside the FieldWorks model, in Motif's own folder beside the project, and are never copied into it. The window has a read-only Corpus Viewer: corpora, their documents, the wordforms in them and each word's contexts.
- A corpus is unapproved material until a person decides each word type. That decision is a **Disposition**: approved, parsed, or needing no analysis, such as a number or a misspelling. It is recorded once per word type, for every corpus.

<div class="break"></div>

### How a corpus gets in

An outside tool fetches and cleans the text (for example eBible or OPUS); Motif ingests and records it. A small JSON bundle carries the origin, the tokenisation, and what each document's licence allows. `motif add-corpus-bundle` reads it. Tokenisation follows the project's writing system, as FieldWorks does, so Motif does not invent gaps.

Licences are recorded per document: reading text to measure coverage is allowed where building a model from it may not be. Ingestion is a command-line step (`add-corpus-bundle`, `add-corpus`, `add-document`); the window does not offer it yet, and Motif never watches a source for changes.

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · Motif -->

# Harvesting a corpus: one query, one result

`motif query corpus forms` runs one query language, a JSON structure with a text form and a builder form that always agree ([ADR 0036](https://github.com/sillsdev/motif/blob/main/docs/adr/0036-motif-query-v2-is-one-json-ast-with-a-text-and-a-builder-view.md)). With a grammar, PanGloss parses every word type of the corpus once and Motif keeps the result as a cached parse index, so later questions are quick.

- **Find affixes and patterns**: words that carry a morpheme in any surface form (`realizes`), `morph()` and `seq()` conditions, sound-pattern conditions, and pairs of words that differ only by an affix
- **Count and sample**: group by any column with token totals, count by morpheme sequence, draw a seeded sample, write the matching words to a file
- **Weigh a change before drafting it**: readings per word, and an estimate of what retiring an entry would lose, labelled as an estimate (`--what-if-retire`); a `--twin` template that rewrites forms from regex groups; `--baseline-grammar` to compare two grammars word by word

The Guide runs the same queries. A block's run line can be a read-only corpus query, shown as a table with an "at least N" count when the parse is incomplete. In Autonomous mode, `guide check` reruns the blocks, `guide check --build` builds the parse index, and an `expect:` bound flags a count that has moved.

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

224 of 3,000 word types match (30 November 2026). Adding `parse.state = none` and `--sample 3` lists three of the 26 unparsed words, as candidates for the next rule.

> **At corpus scale** In the November stress test, an agent tried one Proposal on a copy of the whole Tamil corpus, 89,584 word types: 403 more word types parsed, and none were lost. It was applied on 28 November 2026.

---

<!-- _class: dense -->
<!-- header: Chapter 3 · The loop -->

# The grammar-improvement loop

The Grammar Guide says what to work on, queries over a corpus harvest the evidence, a Proposal is drafted by a person or an assistant, a Trial tests it, and a person reviews and applies it. Every grammar change follows this Proposal lifecycle. Phase 1 must prove the loop with pilot teams and finish the redone window.

![](diagrams/loop.svg)

<div class="trio">

**What the author needs** A good understanding of their language, and the judgement to say whether a proposed change is right. *Not* years of training in computational linguistics.

**What makes it fast** Corpus queries that find the pattern; a parser that does less work per word; an assistant that reads traces so the author does not have to; changes that are safe to try.

**What keeps it honest** The grammar is tuned, never the parser. Evidence names the exact change and project state it measured; the assistant cannot Apply, and a person decides.

</div>

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · Trials -->

# From evidence to a tested change

### A Trial tests the change before anything is applied

A Proposal is tried on a copy of the project. The Trial can pull in the corpus words that share a form the change touches (`trial --siblings`), report how they fared, and be held to the same expectations as the rest, so a change is measured on text it was not written from. The report has three levels (summary, failures, full) and names five red flags, among them new word failures and confirmed readings lost. It gives no verdict; a person reads the counts.

> **Still to come** Choosing the next phenomenon from corpus evidence, and showing the Trial through the Guide, is the redone window. Today these are command-line and Guide steps.

<div class="break"></div>

### One Trial, one outcome

A second Tamil Proposal, applied on 30 November 2026, was tried on a copy first. On the whole corpus (89,584 word types) it gained 197 word types, lost 2 and left 13 with fewer readings. The Trial named both losses, which were bare forms of an import stub the Proposal deleted, before Apply, and they were accepted.

> **Built for review** A change is checked before it lands, not cleaned up after. That is what makes it safe to let an AI suggest changes to a grammar a translation team depends on.

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · Motif -->

# Diagnostics, agents and the command line

### Diagnostics, for experts

- **Proposals**: the single unit of change. A Draft is tried as a Dry Run, then a Trial, then Reviewed, then Applied in one step; a Proposal keeps its rationale and comments ([ADR 0007](https://github.com/sillsdev/motif/blob/main/docs/adr/0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md)).
- **Trials**: before-and-after evidence on a scratch copy ([ADR 0017](https://github.com/sillsdev/motif/blob/main/docs/adr/0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md), [ADR 0021](https://github.com/sillsdev/motif/blob/main/docs/adr/0021-a-trial-review-report-has-three-levels-and-no-verdict.md)).
- **Parsimony**: duplication and broad conditions a sound rule might explain. Advisory unless a project opts in; a person's choice is recorded as a **Ruling**.
- **Speed by Rule**: which rules cost the parser the most work.
- **Why not**: ask why one word did not parse as you expected. `why-not <word> --expect <morphs>` (command line and agents) asks PanGloss, which answers accepted, rejected or unknown, and names the first constraint that failed. The window cannot reach it yet. Separately, the **Why This Analysis?** fold in the Texts word panel, visible with Diagnostics on, shows the trace of the analysis a word got. Diagnostics, not the place to start. In the redesign, both become a **Try a Word** panel outside Diagnostics, which keeps only a strip for the full trace, parser work and a copy of the trace.
- **Timing, statistics and grammar health** over a whole word list: the next page.

### Agents work through the same tools

One command catalogue sits behind the command line, the window and the MCP tools ([ADR 0018](https://github.com/sillsdev/motif/blob/main/docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md)). An assistant can draft, Dry Run, Trial, read the differences and revise. It cannot Apply, and every call is logged. An opt-in Autonomous mode exists for experiments: it can Apply only with a green declared Gate and a message, and never with `--force`.

<div class="break"></div>

### The command line is the mature surface

The command line has grown well past the demonstration it began as:

- **Query**: `query`, `query corpus forms`, `forms explain`, `lexicon find` with filters and batches, `why-not`
- **Guide**: `guide show` and `guide edit`; `guide check` in Autonomous mode
- **Proposals**: Draft, Dry Run, `proposal trial` and `trial delta`, review, Apply
- **Corpora and words**: `add-corpus-bundle`, `add-corpus`, `add-document`, `corpora`, `wordform dispose`
- **Project safety**: `store backup`, `store restore`, a verified backup before any store upgrade, `record export` and `import` with a dry-run review

The next release renames the Guide's verbs and MCP tools (`gdr` becomes `guide`), which will break existing scripts.

> **Stress-tested by agents** In November 2026 agents ran this loop on Tamil, Cebuano and Swahili grammars. The records of the Tamil and Swahili work hold 41 findings from 26 to 30 November; 23 name a Motif or PanGloss issue, and 7 of those are fixed.

> **Settings, not a page** The optional file Handoff, which writes a package of grammar, words and results for a person to share with an AI chat, now lives in Settings.

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · Diagnostics -->

# Diagnostics: timing, statistics and grammar health

A grammar author cannot fix what they cannot see. `why-not` explains one word that did not parse as expected; Diagnostics adds three measures across a whole word list, all from PanGloss.

### Timing

Every word is timed. The slowest words are listed, and a runaway word is stopped at a fixed search limit and reported, instead of hanging the batch.

### Statistics

Run over a representative word list, the statistics answer the questions an author actually asks:

- Where did the time go, and in which parts of the grammar?
- Which rules never produced anything?
- Which rules build forms that no root can finish?

<div class="break"></div>

### Grammar health

`grammar-health` reports structural problems and rules behind stored analyses that no longer parse. It keeps reporting when a comparison cannot finish, and says what it did not measure.

![](figures/health.dc.html)

- **A partial morpheme.** A stem with no category, or an affix with no slot, can attach almost anywhere. The parser then explores far more paths, and **one such entry can slow down every word**, not just the words that use it.
- **Two phonemes that look identical** on screen but are stored differently, so one is silently skipped or the two are confused.

> **The principle** A diagnostic reports evidence; it does not edit the grammar. An unfinished search never proves that a reading is absent.

> > **Why it matters** Statistics make improvement measurable. Motif's new Parsimony checks add evidence about duplication and broad conditions, with the decision left to the linguist.

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · PanGloss -->

# PanGloss: the engine

**PanGloss** carries HermitCrab into a form that runs anywhere. *Words in, morphemes out.*

### Faster, never by guessing

The rule is strict: **a speedup may cost memory or start-up time, never a correct answer.** Motif pins PanGloss v0.35.x. On 30 November 2026, single-threaded (one thread each), on one loaded machine and the same random word types, v0.35.7 parsed about **2.5 times** as many words per second as v0.12.2 on Tamil, **2.4 times** on Swahili and **2.2 times** on Cebuano, and loaded the large Cebuano project up to 4.3 times faster. Against HermitCrab (Nov 2026 development build) it parsed **27 times** as many words per second on Tamil. That build already includes the November 2026 speed work, so it is not the HermitCrab users have today. There is no ratio for the other two: FieldWorks cannot export the Swahili project for HermitCrab, and HermitCrab stalled on one Cebuano word that PanGloss parses in milliseconds.

Ratios are medians of five interleaved runs; the machine was heavily loaded, so treat them as approximate. Measurements name their grammar and word set; a result on one is not a promise for every language.

- **Shared with HermitCrab.** Better algorithms are being built in HermitCrab and SIL.Machine. PanGloss follows them, and a speedup found on either side can move to the other.
- **Less work per word.** Separate deterministic counts agree: an affix prefilter cut Tamil instructions by 84.94% on a 24-word set (Windows) and work steps 3.9 to 7.5 times (Linux), while on Swahili and Sena Linux work steps rose slightly (1.6%, 0.6%).
- **Parallel work.** Batches spread words across several threads; Motif uses at most half the machine. One 300-word Mbugwe batch went from 1,608 s to 424 s with identical analyses. A difficult single word still sets the floor.

<div class="break"></div>

### Faithful where it matters

PanGloss ports HermitCrab's algorithms and checks their behavior against its conformance fixtures. It opens FieldWorks projects directly, with no export step. Where it differs from HermitCrab, the difference is documented and tracked, and fixes found along the way are proposed upstream. XAMPLE comparisons use separate FieldWorks witnesses.

![](figures/conformance.dc.html)

> **Checked, not assumed** Documented differences and unsupported patterns stay visible, so an author can judge the engine on their own data.

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · PanGloss -->

# PanGloss: where it runs

### Deployable anywhere

Rust builds a single native program for Windows, macOS and Linux, with no runtime to install. The engine is built to be used as:

| Surface | For |
|---|---|
| `pangloss` command line | Scripts, CI, AI agents, Motif |
| C library interface | FieldWorks, Paratext, other native hosts |
| WebAssembly | Browsers and web pages |
| Language Pack (`.pgpack`) | One data-only file holding a compiled grammar: no code, so it is safe to share |

Native command-line releases now exist for Windows, macOS and Linux. The other surfaces exist in source; host integration and broader deployment remain ahead.

<div class="break"></div>

### Near-instant parsing waits for Phase 2

Compiling a grammar into a much faster form could make parsing near-instant. The research is promising but unproven, so Phase 1 does not depend on it. It is the centrepiece of Phase 2.

> **Why a port** The aim is to keep the grammars people already built. Behavioral checks and explicit limits let an author evaluate the engine on their own data.

<!--
Measured parallel-batch example: Motif 0.2.0-beta002 release notes record 300 Mbugwe words on a
20-processor Windows machine at 1,608 s before and 424 s after, with identical analyses.
One capped word still took 397 s. This is throughput evidence, not a general Rust-versus-C#
speedup or evidence that the 50× Phase 1 target has been met.
Source: docs/release-notes/0.2.0-beta002.md; commit e83791a74.
-->

---

<!-- _class: cards2 dense -->
<!-- header: Chapter 3 · Deployment -->

# Putting grammars to work in Paratext

Paratext is where Bible translation happens: more than 15,000 users in nearly 550 organisations. It already has a word list, a spelling-status workflow, a prefix-and-suffix morphology check and a word-for-word interlinearizer. Phase 1 puts a real grammar behind them, as two features translators feel on the first day. **The Paratext 10 app is planned, not built**: *motif-Bible* would be an interlinearizer with a small Guide panel and one proposed grammar update at a time ([ADR 0025](https://github.com/sillsdev/motif/blob/main/docs/adr/0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md)).

- **Automatic back-translations** Each verse gets a literal, word-by-word gloss built from the grammar's analysis: root meaning plus what each affix contributes. Consultants read a draft in a language they don't speak; teams spot where a word does not say what they meant. Later work turns morpheme glosses into natural phrases.
- **Spelling detection** A word the grammar cannot build is flagged. Unlike a word list, the grammar accepts the thousands of correct forms no list contains, and catches the misspellings a list would miss. Inconsistent spellings of the same word across a book are grouped for the team to resolve.

![narrow](figures/verse-checked.dc.html)

### Why hundreds of languages, not a handful

Any translation team with a FieldWorks lexicon and some interlinear text already has most of a grammar's raw material, and many already have a grammar under way. With better diagnostics and an AI assistant, turning that into a working grammar becomes a project of weeks. The reward, back-translations and spelling checks, is something every team wants. **For Bible translation, this is a clear win.**

### Why it serves translation from day one

Consultant checking, back-translation and spelling consistency already cost translation projects real time and money. Phase 1 reduces all three, using software SIL already stewards, on content SIL already works with.

---

<!-- _class: cols dense -->
<!-- header: Chapter 3 · FieldWorks -->

# From demonstration to FieldWorks

Motif is not meant to become one more program for a translation team to install. What proves itself there is meant to move into FieldWorks, where grammars are already built.

### Phase 1: into FieldWorks

![](figures/moves-home.dc.html)

### How the move stays small

Motif is built on .NET 10 and Avalonia, the same move FieldWorks' own interface work is making, and keeps its views and command core separable, so that a later merge is a move, not a rewrite. **LcmCrdt** is the planned storage route: keeping a project in FW Lite's change history as well as a `.fwdata` file ([ADR 0026](https://github.com/sillsdev/motif/blob/main/docs/adr/0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md), still Proposed). It is planned, not built. Until then, the two are designed to meet at one point: at a save, FieldWorks releases the project, asks Motif to apply the pending changes, and reloads.

<div class="break"></div>

### Phase 2: perhaps its own app

Phase 2 works with parallel texts and statistical word harvesting: tens to hundreds of megabytes of outside text that does not belong in a FieldWorks project. Whether that work lives in FieldWorks or in a companion app is still open, and is a decision to make with the FieldWorks team.

### Built with the people who know these grammars

HermitCrab's maintainers and FieldWorks' developers know these grammars, and the people who build them, better than anyone. Speedups, diagnostics and interface work should flow both ways.

> > **A demonstration, not a new product** Motif lets new ideas meet real grammars quickly, without putting a stable, widely used FieldWorks at risk. What works goes home to FieldWorks.

---

<!-- _class: chapter c4 -->
<!-- header: Chapter 4 -->
<!-- _paginate: false -->

![](art/chapter-4.svg)

###### Chapter 4

# Phase 2: Every language community

---

<!-- _class: axes -->

# Phase 2 at a glance

Usable for the flourishing of all language communities.

| | Phase 1 | Phase 2 | How |
|---|---|---|---|
| **Speed** | 50× faster (target) | **Near-instant, as fast as typing (goal, to be proven)** | PanGloss 2.0 compiles a grammar into a faster form that suggests answers almost at once; the full engine checks each one |
| **Easy to build** | Diagnostics and AI help | **AI generates changes; the lexicon is harvested statistically** | Motif 2.0, perhaps as a companion app, learns from parallel texts across many domains and integrates statistical tools |
| **Deployment** | FieldWorks and Paratext | **Wikipedia, Firefox, LibreOffice, Keyman prediction, literacy apps** | Language Packs that any host can load, published through a shared library |
| **Languages** | Hundreds | **Every community that wants one** | A shared library where communities publish grammars for spell checkers, predictors and more |
| **Completeness** | Scripture | **News, health, literacy, primary education** | Grammar coverage checks and report cards that show where a grammar is thin |

![narrow](figures/circles.dc.html)

---

<!-- _class: cols dense -->
<!-- header: Chapter 4 · PanGloss 2.0 -->

# PanGloss 2.0: as fast as typing?

### The goal, still to be proven

Phase 2 aims for parsing that feels instant: fast enough to check each word as it is typed, on a phone as well as a desktop. The fastest analysers in the world get there by compiling a grammar ahead of time into a compact, quick form. Whether PanGloss can do the same for FLEx grammars, across everything they describe, is what Phase 2 has to show.

### Fast suggestions, checked answers

A compiled grammar can be subtly wrong, because some rules are hard to capture in one. PanGloss 2.0 is designed to avoid that risk with **propose-and-confirm**: the fast form *proposes* likely analyses almost at once, and the full HermitCrab engine *confirms* each one.

The design requires the fast form to propose every valid analysis: confirmation cannot recover one it missed. Today unsupported shapes can refuse compilation. Phase 1 uses the full engine; broad, safe acceleration is still to be proven.

> **Early, not proven** Early experiments are encouraging, with matching answers on the words compared. The approach has not yet been tested across real translation grammars, and some parts of a grammar still need the full engine.

<div class="break"></div>

![](diagrams/propose-confirm.svg)

---

<!-- _class: cols dense -->
<!-- header: Chapter 4 · PanGloss 2.0 -->

# PanGloss 2.0: spelling and prediction

### From detection to correction

Detection says a word is wrong. Correction says what was meant. It is designed to layer five signals, each meant to be cheap enough to run as someone types:

1. **Likely typos**: common slips matched quickly to real words
2. **Keyboard distance**: nearby keys on the actual layout make a slip more likely
3. **Sound-alikes**: spelling-by-ear errors, matched through the language's own sound rules
4. **Diacritics**: missing or misplaced accents and tone marks, restored only to words the grammar can build
5. **Context**: which words usually appear together in real text

### Restoring diacritics

French checkers such as LanguageTool and Antidote already flag missing accents, and a Keyman keyboard can suggest *naïve* for *naiv*. In many minority languages the marks carry meaning: in Yorùbá and Igbo, tone marks tell apart words otherwise spelled alike, yet people often type without them. A grammar adds what a word list cannot: it proposes only the marked forms it can build, and a tone rule it encodes rules out the rest. Where two marked words are both valid, context decides. Tidying how text is stored cannot do this: it never restores a missing mark.

### Built from lots of text

PanGloss 2.0 learns from large text collections which words occur, how they are analysed and which appear together, so correction and prediction reflect how the language is really written.

<div class="break"></div>

### Prediction

A keyboard that predicts words needs to know which words exist. Keyman's predictive text today is built from word lists with frequencies. A grammar can generate those lists, including the valid forms a collected list would miss, and a later integration can ask the grammar directly.

### Hosted

The same engine in WebAssembly powers language-analysis websites: paste text, see every word analysed, no installation.

![](figures/correction.dc.html)

> **Why this matters for small languages** Where little text has been published, there is not enough data to learn spelling statistically. A grammar supplies what the data cannot.

---

<!-- _class: cols dense -->
<!-- header: Chapter 4 · Motif 2.0 -->

# Motif 2.0 and a shared library

Phase 2's work over large bodies of text may live in its own app rather than in FieldWorks. *Motif 2.0* names that work wherever it lands.

### AI that proposes the grammar

In Phase 1, the AI explains and drafts one change at a time. In Motif 2.0 it works from **parallel text**: translations of the same content in the language and in a language of wider communication, across many domains. From them it proposes new lexical entries and rules as Proposals, which people review exactly as before.

![](figures/parallel.dc.html)

### Statistical harvesting of the lexicon

Parts of this already ship. `query corpus forms` finds, counts and samples the words a grammar cannot parse, and `--what-if-retire` estimates what retiring an entry would lose. Words the grammar cannot yet parse are the work queue. Statistical tools cluster them, suggest likely roots and affixes, and rank them by how often they occur, so authors spend their time where it matters most. This automated proposal stays in Phase 2.

<div class="break"></div>

### Publish to the library

When a grammar is good enough, its community can publish it as a Language Pack, with its report card attached.

### A shared library of grammars

A public home for grammars, looked after by SIL or a partner such as the Wikimedia Foundation, where language communities publish grammars and any tool can use them:

- **Spell checkers** in Firefox, LibreOffice and other editors
- **Predictors** in Keyman keyboards and on phones
- **Glossers** for websites, publishers and AI systems

A Language Pack contains data only, never executable code, so a host can load one from a stranger without running a stranger's program.

> **Ownership** A language's grammar belongs to its community. The library makes sharing easy; it must also make it the community's choice. Licensing and consent are part of the design, not an afterthought.

---

<!-- _class: cards dense -->
<!-- header: Chapter 4 · Deployment -->

# Where the grammars land

- **Firefox and LibreOffice** Spell checking that understands how words are built, through the same engine in WebAssembly and as a native library.
- **Keyman prediction** SIL's keyboard platform, which supports typing in more than 2,500 languages, suggesting whole words built from their parts.
- **Wikipedia** Editing help across 364 language editions; in a small language, each article is a real share of everything written in it.
- **Literacy and spelling app** Helps learners practise their language's standard spelling, tone marks included, and helps publishers apply it.
- **Language-analysis websites** Paste a text and see every word analysed, for teachers, researchers and curious speakers.
- **AI back-translation** Instant, structured back-translations for people and for AI systems working in languages they barely know.

![](diagrams/hosts.svg)

---

<!-- _class: cols dense -->
<!-- header: Chapter 4 · Completeness -->

# Report cards for completeness

A grammar built on Scripture knows Scripture's words. A health leaflet or a maths textbook will use many it has never seen. Phase 2 measures this directly, so a community knows what its grammar is ready for.

### Three measures of reach

- **Text Coverage** (in the Motif demonstration today): what share of the words in the chosen texts the grammar parses
- **Grammar coverage**: the same measure over a named collection of texts, so a health leaflet and a gospel can be scored apart
- **Feature coverage** (designed): which combinations of affixes and slots the texts actually use, and which the grammar allows that no text shows. Each leftover is either a rule that is too broad or a word nobody has collected yet, and a person decides which

<div class="break"></div>

### A report card

![](figures/report-card.dc.html)

Report cards travel with the Language Pack, so a host can decide whether a grammar is good enough for its use, and a community can see where to work next.

> **Broader adoption** Report cards turn "is this grammar any good?" into a question with a published answer, which is what partners outside SIL will need before they ship it.

---

<!-- _class: chapter c5 -->
<!-- header: Chapter 5 -->
<!-- _paginate: false -->

![](art/chapter-5.svg)

###### Chapter 5

# Risks, costs and next steps

---

<!-- _class: cards dense -->

# What could go wrong

- **Grammar-building is still skilled work** AI and diagnostics lower the bar; they do not remove it. **Mitigation:** Phase 1 starts with teams that already have FieldWorks data, a grammar under way and linguistic support, and measures how long a grammar really takes.
- **Speed targets are targets** 50× and near-instant parsing are goals, not measurements across real grammars, and some parts of a grammar may never compile safely. **Mitigation:** publish a benchmark on real translation grammars at each milestone; whatever resists compiling takes the full engine, costing speed, never answers.
- **Working apart** Building beside HermitCrab instead of with it would split effort and lose decades of knowledge. **Mitigation:** plan with the SIL.Machine and FieldWorks maintainers from the start; conformance keeps PanGloss answering to HermitCrab, and improvements flow both ways.
- **Adoption outside SIL** Browser makers and encyclopedias will not ship tools they cannot evaluate. **Mitigation:** report cards, data-only Language Packs, open formats, and early partner conversations.
- **Prior art** Giellatekno and Divvun have built fast spelling and language tools for minority languages since 2001, now across more than 100 languages. **Mitigation:** PanGloss is complementary: it starts from grammars FLEx users already have, and checks every fast answer against the full engine. We learn from their best techniques.
- **The window redesign** The window is being redone around the Grammar Guide so that a normal user makes progress. The risk is UX: a new layout may not help the people it is for. **Mitigation:** the design in ADR 0001 (five working things, Diagnostics behind a switch), and testing with pilot teams before it replaces today's window.
- **Community ownership** Publishing a grammar is publishing a community's knowledge. **Mitigation:** consent and licensing built into the shared library from the start.

---

<!-- _class: cols -->

# What it costs, and who pays

### Phase 1: SIL, justified by translation

Phase 1 builds on work already under way. PanGloss runs today, and Motif runs as a working demonstration; what remains is finishing PanGloss, moving what Motif has demonstrated into FieldWorks, integrating with Paratext, and supporting the first translation teams as they build grammars.

With modern tools the engineering is a small team working alongside the FieldWorks and HermitCrab maintainers, not a department. The larger cost is linguistic: supporting teams as they take their grammars further.

**Its return** is measured in consultant time, faster checking and better spelling in translation projects, which SIL already pays for today.

![](figures/phases-carried.dc.html)

<div class="break"></div>

### Phase 2: SIL with partners

Phase 2 reaches beyond SIL's own software, so it needs others:

- **Wikimedia Foundation** for Wikipedia, and possibly as a neutral home for the shared library
- **Mozilla** and **The Document Foundation** for Firefox and LibreOffice
- **Literacy and education organisations** for the spelling app and school content
- **Funders of language technology and development**, since the benefits are in literacy, health and education, not only in translation

> **If only for acceptance** Even where SIL could build a piece alone, a partner's name is what makes a browser, a ministry of education or a publisher trust it.

---

<!-- _class: cols -->

# Next steps

![wide](figures/road.dc.html)

### For Phase 1

1. **Finish the redesign** (being redone). The Guide-centred window, tested with pilot teams.
2. **Run pilots** (to start). Choose five to ten Bible translation teams with a FieldWorks lexicon, interlinear texts, a grammar under way and a willing consultant, and publish a baseline of today's parse speed and Text Coverage on their data.
3. **FieldWorks integration** (planned with the maintainers). Agree a shared plan with the FieldWorks and HermitCrab teams, so speedups and tools flow both ways, and move what Motif has demonstrated into FieldWorks.
4. **LcmCrdt** (planned, not built). Keep a project in FW Lite's change history, as ADR 0026 proposes.
5. **Paratext** (planned, not built). The Paratext 10 app, with back-translations and spelling detection for the pilot teams.
6. **Report.** Time to a working grammar, speedup achieved, and what translators and consultants say.

<div class="break"></div>

### For Phase 2

1. **Open the conversations now.** Wikimedia, Mozilla, The Document Foundation, Keyman, and one literacy partner.
2. **Agree the shared library's steward** and its licensing and consent model.
3. **Prove one grammar end to end**: from FieldWorks to a spell checker in LibreOffice and a Keyman predictor, with a report card.

> > **The decision in front of us** Phase 1 is a Bible translation tool that serves translation from day one and builds on decades of SIL's work. Say yes to it, and the foundation for a working grammar for every language gets built along the way.

---
<!-- _class: cols dense -->
<!-- header: Appendix -->

# Glossary

**Affix** A piece added to a root: a prefix, suffix, infix or circumfix.

**AMPLE** SIL's morphological parser from 1988, and the basis of XAMPLE.

**Assessment** A stored PanGloss measurement of one kind; unfinished searches are recorded as incomplete.

**Corpus** A body of running text collected for a project: its documents in order, with repetitions and source information. Its files sit outside the FieldWorks project. Not a Text.

**Disposition** A word type's final state in a Corpus: approved, parsed, or decided to need no analysis, such as a number or a misspelling.

**Dry Run** What a Proposal would do, computed by applying it to a throwaway copy of the project and reading the effects back from the engine, never by predicting them.

**FieldWorks (FLEx)** SIL's desktop software for lexicons, texts and grammars.

**FLExTrans** A machine-translation system built on FieldWorks data.

**Grammar** A description of how the words of a language are built.

**Grammar Guide** The readable story of a language's grammar, kept in the FieldWorks project and read in Motif.

**HermitCrab** SIL's rule-based morphological parser, designed by Mike Maxwell and built into FieldWorks by Damien Daspit; now part of SIL.Machine.

**Keyman** SIL's keyboard platform, with predictive text.

<div class="break"></div>

**Language Pack** One data-only file holding a compiled grammar, loadable by any PanGloss host.

**Morpheme** The smallest piece of a word that carries meaning.

**Motif** A working demonstration of tools for building, measuring and changing grammars; what proves itself moves into FieldWorks.

**PanGloss** A port of HermitCrab to Rust: the same algorithms, portable and measurable.

**Paratext** SIL and the United Bible Societies' software for Bible translation.

**Parser** Software that works out what a word is made of.

**Proposal** A stored, named set of changes to a project, reviewed as one unit and then applied or discarded.

**Ruling** A person's durable choice on one Parsimony recommendation: fix, keep, ask or defer.

**Trial** One attempt at a Proposal on a throwaway copy of the project: its Dry Run plus one or more Assessments.

**Try a Word** The FieldWorks name for a planned panel in the redone window, reachable from any word and outside Diagnostics. Its five sections are Analyses, Why this?, Why not..., In a Trial and In the corpus. Not built yet. On the command line it is planned as `motif try-word`, replacing `motif trace`, which is the current verb; `why-not` stays as the focused verb.

**Why not** A tool (`why-not`, on the command line and for agents) that takes the morphs you expected for a word and names the first constraint that blocks them.

**Why This Analysis?** A fold in the Texts word panel, visible with Diagnostics on, that shows the trace of the analysis a word got.

**XAMPLE** FieldWorks' AMPLE-based morphological parser.

---

<!-- _class: cols dense -->
<!-- header: Appendix -->

# Sources and further reading

### History

- Weber, Black and McConnel, *AMPLE: A Tool for Exploring Morphology*, SIL, 1988
- Antworth, *PC-KIMMO: a two-level processor for morphological analysis*, SIL, 1990
- Maxwell, "Two Theories of Morphology, One Implementation", SIL Electronic Working Papers 1998-001
- Black and Simons, "The SIL FieldWorks Language Explorer Approach to Morphological Parsing", 2006
- FieldWorks 6.0 announcement, FLEx list, May 2009
- [FLExTrans](https://software.sil.org/flextrans/) · HermitCrab in [SIL.Machine](https://github.com/sillsdev/machine)

### The projects

- PanGloss: README, the grammar diagnostics guide and the spell-checking plan
- Motif: current architecture, beta release notes, shared Help, corpus ingestion, and ADRs 0001, 0005, 0007, 0017, 0021 and 0036

<div class="break"></div>

### Measurements quoted

- Half an hour for 7,000 Amharic words, one in six stopped at five seconds: a Motif cross-repository measurement, August 2026
- Mbugwe parallel batch, 1,608 s to 424 s for 300 words: Motif beta002 release notes, October 2026; one 20-processor Windows machine
- 5–10× from algorithm work: HermitCrab development in SIL.Machine, 2026
- PanGloss benchmark, 30 Nov 2026 ([sillsdev/PanGloss PR 612](https://github.com/sillsdev/PanGloss/pull/612)): v0.35.7 against v0.12.2 (about 2.5× Tamil, 2.4× Swahili, 2.2× Cebuano) and against HermitCrab (Nov 2026 development build) (27× on Tamil only), single-threaded, on a machine under load; random word types, medians of five interleaved runs
- Affix-prefilter counts (84.94% fewer Tamil instructions, 3.9 to 7.5× fewer work steps, small rises on Swahili and Sena): the PanGloss CHANGELOG
- Motif agent stress-test records, November 2026 (internal; available on request): 41 findings from the Tamil and Swahili work, 26 to 30 November, of which 23 name a Motif or PanGloss issue and 7 of those are fixed; a Tamil Proposal tried on the whole corpus (89,584 word types) on 28 November, 0 lost and 403 types gained; a second Tamil Proposal on 30 November, 197 gained and 2 lost, both named by the Trial before Apply and accepted
- Swahili `query corpus forms` example (words containing -ana): 3,000 word types, 30 November 2026

---

<!-- _class: cols dense -->
<!-- header: Appendix -->

# Sources and further reading, continued

### Background figures

- 7,159 living languages: [Ethnologue, 28th edition](https://www.ethnologue.com/) (2025)
- 4,457 languages with translation in progress: [Wycliffe Global Alliance](https://wycliffe.net/global-scripture-access/) (August 2025)
- 15,000+ Paratext users, ~550 organisations: [paratext.org](https://paratext.org/about/who-uses-paratext/)
- 2,500+ languages in Keyman: [keyman.com](https://keyman.com/)
- 364 Wikipedia editions: [Wikimedia Meta](https://meta.wikimedia.org/wiki/Wikipedia) (September 2026)
- 2,253 forms of a Finnish noun: [COLING 2018 paper](https://aclanthology.org/C18-1137.pdf)

### Background

- [FieldWorks](https://software.sil.org/fieldworks/) · [Paratext](https://paratext.org/) · [Keyman](https://keyman.com/)
- [Divvun](https://divvun.org/) and [Giellatekno](https://giellalt.github.io/): finite-state language technology for minority languages
- Chapter maps: [Natural Earth](https://www.naturalearthdata.com/) (public domain)
