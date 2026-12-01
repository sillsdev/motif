---
title: "\"All inflection classes except X\" is a parent class plus a default class"
implements: src/SIL.Machine.Morphology.HermitCrab/MprFeatureSet.cs, src/SIL.Machine.Morphology.HermitCrab/MprFeatureGroup.cs, src/SIL.Machine.Morphology.HermitCrab/MorphologicalRules/AffixProcessAllomorph.cs
black_sections: "2.1.2.6 Inflection classes; 2.1.2.6.1 Inflection subclasses (rule 29, 3b)"
category: feature-system
when_to_use: "an affix or allomorph must go on every stem except those of one inflection class, or unclassed stems lose every class-restricted allomorph"
---

## FieldWorks cannot say "not X"

FieldWorks has no negated inflection class. The HermitCrab loader lowers an inflection class only to the
allomorph's `RequiredMprFeatures` (`FieldWorks Src/LexText/ParserCore/HCLoader.cs` lines 1106, 1118, 1145, 1164, 1172);
`ExcludedMprFeatures` is set in one place only, for irregularly inflected variant types (line 1766). Motif writes only what
FieldWorks can create (ADR 0003, ADR 0037), so `compose-edit-affix-inflection-classes` takes classes to require and has no
`exclude` field; an intent that carries one is refused with a pointer to this page.

## The idiom: a parent class and a default

Black's rule 29, 3b (conceptual introduction, `sources/black-flex-conceptual-intro-fulltext.txt` lines 1396-1414): an
allomorph tagged with a main-level class goes on stems tagged with that class or with any subclass of it, to any depth. The
parser reads the class hierarchy, so a restriction to a parent admits all its subclasses (`LoadAllInflClasses`,
`HCLoader.cs` lines 2642-2657).

To say "every class except X":

1. Leave X a top-level class.
2. Create one parent class P and put every other class under it as a subclass. A new class:
   `compose-author-inflection-class` with `parent`. An existing class: `compose-edit-inflection-class-parent`.
3. Restrict the affix or allomorph to P with `compose-edit-affix-inflection-classes`.
4. Give the part of speech a default inflection class that is a subclass of P with
   `compose-edit-part-of-speech-inflection-class-default`.

Step 4 matters. Black (lines 1224-1226): the parser uses the default class for any stem not tagged with one; the default
is inherited from parent parts of speech (`HCLoader.cs` lines 2685-2695). A stem with no class and no default carries no class
feature, so a class-restricted allomorph never matches it. Without a default, "everything except X" silently loses every
unclassed stem. Dry Run warns: "N unclassed stems of <category> cannot take <affix>".

## Opt-in instead

If the stems that take the affix are the short list, tag them with an exception feature (ProdRestrict) and have the affix
require it (`HCLoader.cs` lines 1043-1050). That is "include only", not exclusion, and it needs no class change.

## Traps

- A default class changes which stems match every class-restricted allomorph of that part of speech; read the Dry Run delta.
- Black (lines 1228-1232): in an entry with any class restriction and some allomorphs constrained by environments, tag every
  allomorph with the classes it goes on, or the untagged ones are wrongly constrained.
- Moving a class keeps its stems and its affix restrictions. An affix restricted to a class that moved under P is then restricted to a subclass only; re-restrict it to P where the whole group is meant.
