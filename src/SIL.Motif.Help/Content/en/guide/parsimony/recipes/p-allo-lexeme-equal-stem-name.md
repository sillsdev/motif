# Lexeme-equal stem alternates

This check finds a stem-named alternate (`MoStemAllomorph`) whose form equals the entry's untagged lexeme form across all vernacular writing systems, only when four safety guards all hold: (a) phone environments, abstractness, morph type, and inflection classes match the lexeme form; (b) the lexeme form carries no stem name; (c) no sibling stem-named alternate on the same entry has an overlapping `MoStemName.Regions` feature structure; and (d) the alternate has zero external referrers (no ad hoc prohibitions, statement references, `WfiMorphBundle` text analyses, or derivational affix `from_stem_name` restrictions naming the alternate's stem name).

## Analyse

Read the entry, the alternate GUID, the lexeme form GUID, and the stem name. Because the alternate carries no distinct form or conditioning and no sibling stem name excludes the untagged lexeme form in any overlapping region, the lexeme form already covers every context the alternate served. If analysis evidence or `statement_reference` is unavailable, this check reports `Inconclusive` rather than assuming zero referrers.

## Ruling

This finding has no closed Notebook subject, so it cannot be recorded with a ruling yet. Note the decision in the review conversation instead.

Classify the result as a safe-drop candidate or as retained for a reason outside the checked guards.

## Ask the linguist

Ask whether the stem-named alternate is redundant with the untagged lexeme form now that no sibling stem name overlaps its regions. Include the entry ID, alternate ID, lexeme form ID, and stem-name ID.

## Update

No single typed action drops a lexeme-equal alternate automatically. Retire the alternate via `compose-batch` after checking any downstream expectations.

## Verify

Re-run the check and run a parser comparison across affected words to confirm that all approved readings remain unchanged after the alternate is removed.

## Grounding

Black 2018 §3.7.1 describes how stem names select stem allomorphs and exclude untagged lexeme forms when another stem-named allomorph matches.

- **[black-2018]** — H. Andrew Black. 2018. “Introduction to Parsing.” SIL FieldWorks technical document, 12 April 2018. [Source](https://software.sil.org/fieldworks/help/technical-documents/). Describes stem-name selection and mutual exclusion between stem-named allomorphs and untagged lexeme forms.
