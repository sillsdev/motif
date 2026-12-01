---
title: "An earlier allomorph with an environment, or none, blocks the later allomorphs of its morpheme"
implements: src/SIL.Machine.Morphology.HermitCrab/Allomorph.cs, src/SIL.Machine.Morphology.HermitCrab/RootAllomorph.cs, FieldWorks Src/LexText/ParserCore/HCLoader.cs
category: allomorphy
symptom: missing-parse
grammar_visible: partially
---

## What it is

Allomorphs of one morpheme are applied disjunctively, in order. FieldWorks' loader adds an entry's alternate forms first and
its lexeme form last. A later allomorph is dropped from a word when an earlier one has no environment, or has an environment
that holds in the word, unless the two free-fluctuate. A conditioned alternate therefore blocks the unconditioned lexeme form
wherever its environment holds, and words that needed the lexeme form lose their parse.

## The mechanism

- `Allomorph.IsWordValid` checks the earlier allomorphs and fails the word with `DisjunctiveAllomorph`.
- Neighbours free-fluctuate only when every constraint is equal (`ConstraintsEqual`): the same environment set and, for roots,
  `IsBound`; for affixes also the inflection-class features, left-hand side and environment features. FieldWorks makes one
  affix allomorph per environment, so affix forms with more than one environment do not free-fluctuate.
- An earlier class-restricted affix allomorph blocks only words of that class.

## The fix

Give the blocked text its own alternate with the same environment, listed so the two are neighbours. Motif's Dry Run warns when
a Proposal creates this shape. It compares environment text after normalising whitespace, so overlap between different
environments is not detected. It also ignores the input pattern of an affix process, so a reduplication or infix alternate that
never applies is still treated as a blocker. A bare alternate for some inflection classes before a form for more classes is the
per-class form and is not reported.
