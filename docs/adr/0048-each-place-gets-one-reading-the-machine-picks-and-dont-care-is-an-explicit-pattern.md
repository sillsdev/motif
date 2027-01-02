# 0048. Each place gets one reading, the machine picks, and "don't care" is an explicit pattern

**Status:** Accepted, 2026-12-16 (owner decision, confirmed "yes it's right"). This ADR describes a decision, not a feature that exists: nothing here is built. The method for choosing a reading is not decided (see "Not decided").

All examples are made up or English.

## Context

A doubled word has two or more readings (CONTEXT.md, Doubled word). Until now Motif asked a person to settle it, or to excuse it with an Ambiguity Pattern ([ADR 0044](0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md)). With thousands of places, a pile of undecided words waiting for a person does not scale, and a person cannot be asked place by place. Approval is already per Occurrence ([ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) D14): an Occurrence holds at most one settled reading.

## Decisions

### D1. Each place gets one reading

An Occurrence has one reading, and the same word may mean different things in different places: "bank" is a river edge in one verse and a lender in another. A count is never split between readings.

### D2. The machine picks at every place; a pick is weak when the evidence is thin

The machine decides every place. No set of undecided words waits for a person. When evidence is thin it still picks the best reading and marks the pick weak, and weak picks are reviewed first. That holds for thin evidence, not for evidence against every reading: then the machine answers "none of these fits" (D6). A **Pick** is the machine's answer at one Occurrence: one reading, or "none of these fits" (new term, CONTEXT.md).

A Pick is not an Opinion, an Agent Approval or an Agent Disapproval. An Agent Approval or Agent Disapproval is about a reading (an analysis), cites the Grammar Guide, and lives in the FieldWorks project, where D16 of ADR 0024 puts it. A Pick is about one place and lives in Motif's own data, which can be recomputed. A Pick is shown and counted apart from a person's approval, and a person's choice always wins.

**A Pick never makes a doubled word accounted for.** The doubled-word rule in CONTEXT.md (accounted for when all its readings are approved or carry an Agent Approval, or an applied Ambiguity Pattern covers its variation) does not change, and a Pick is none of those. So a Pick cannot hide a grammar fault. Two readings of one word that differ only because the lexicon has a duplicate entry, or that carry the same gloss, stay on the unaccounted list while the Pick supplies a reading for counts and for reading the text. Giving each such word a likely cause on that list is a proposal, not decided.

### D3. "Don't care" is explicit: an Ambiguity Pattern, for one word or a class

When the difference between readings does not matter, that is said once, as an Ambiguity Pattern in the Grammar Guide (ADR 0044): "you (singular or plural)" for one word, or a class of words whose readings differ by the same morphemes. Counts and alignment then treat the pattern's alternatives as one item. A pattern keeps excusing a doubled word as before; this ADR adds what it does to counting and alignment (see Amendments).

If no pattern covers a word, we care, and every place gets its own label.

### D4. The order at a place

1. A person's approval of one reading at that place (ADR 0024 D14).
2. Otherwise an applied Ambiguity Pattern that covers the word: the place counts as the pattern's one item.
3. Otherwise the word's only reading.
4. Otherwise the machine's Pick: one reading, or "none of these fits", which is a place with no reading.

Frequencies count the picked reading, or the pattern's one item. A "none of these fits" place is counted on its own, under no reading. A count is never shared between readings.

### D5. People review in the Grammar Guide, not place by place

A Guide section shows the rule, the counts, sample verses and the weak cases. A person can approve a whole group or correct single places. A group approval is saved as one approval per place, and each is the counted-elsewhere action of ADR 0024 D14, with its exact-set and stale checks, so a group approval never replaces another approved reading or approves a stale place.

### D6. "None of these fits" is an answer

A person or the machine can say that none of the readings fits a place. The place then has no reading. It is counted on its own, not under any reading, and the Guide lists it as a likely missing meaning. It is a statement about the grammar, not an approval. A person's "none of these fits" wins over the machine's, as a person's choice wins everywhere.

### D7. What is kept where

FieldWorks keeps what people decide: Ambiguity Patterns, Guide sections, and people's approvals (and, as before, Agent Approvals and Agent Disapprovals where D16 of ADR 0024 puts them). Motif's own data keeps the machine's Picks, which are recomputable, and no decision of a person depends on one.

### D8. Translation and alignment

Also settled by the owner: a translation is its own Source, linked to the original by the Segment IDs they share (ADR 0024 D19); pairing the ranges of two Bibles uses Machine's `AlignRows` with default options; scripture inside FieldWorks Texts is not supported. Scripture is not read from FieldWorks Texts; the sentences copied into a Decisions Text are never a Source or a Segment of scripture.

## Amendments to other documents

- ADR 0044: a pattern was made to excuse doubled words and to be matched by morpheme identity. It now also says what one item counts as, and alignment uses it (D3 above). Its matching, staleness and approval rules are unchanged. ADR 0044 carries a pointer here.
- CONTEXT.md: **Ambiguity Pattern** gains the counting and alignment sentence; **Pick** is new; **Agent Approval** says it is about a reading and is not a Pick; **Accounted-for** says a Pick never accounts for a doubled word.
- ADR 0024 D16 puts every decision about a word into the FieldWorks project, the assistant's too. A Pick is not such a decision; it lives in Motif's data too, as its own kind of record. D16 is unchanged.

## Not decided

- The method for choosing a reading at a place (what evidence, how it is weighed, when a Pick is weak). The rig compares ways of choosing on about 200 hand-marked places, sampled by word with at most three places for each, before Motif builds any of this.
- Whether a doubled word that is a likely grammar fault shows a "likely cause" (D2); a proposal only.
- Whether one group approval in the Guide may span several Sources (ADR 0024 D14 binds the counted-elsewhere action to one named Corpus or Text).
- What a Pick costs to store for a large Source, and when it is recomputed.

## Consequences

- No Pick, weak flag, "none fits" answer, group approval or pattern-as-one-item count exists today. The documents describe where they will go.
- Because a Pick is not an Agent Approval, the accounted-for rule and the Trial gate that read it need no change.
