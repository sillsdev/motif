# Same-shape stem-name forms

This check finds a lexical entry carrying two or more stem alternates (`MoStemAllomorph`) with identical forms across vernacular writing systems, identical ordered phone environments, identical abstractness, identical morph type, and identical inflection classes, differing only in stem name. Per Black §3.7.1, a single `MoStemName` may hold multiple feature-structure regions (`MoStemName.Regions`), so per-cell alternates of identical shape can be consolidated onto one shared multi-region stem name.

## Analyse

Read the entry, the listed alternate GUIDs, and their distinct stem names. Confirm that the alternates differ only in their `MoStemName` assignment and that combining those stem-name regions does not collide with any other alternate on the same entry.

## Ruling

This finding has no closed Notebook subject, so it cannot be recorded with a ruling yet. Note the decision in the review conversation instead.

Classify the result as a consolidation candidate onto a shared multi-region stem name, or as intentionally separate entries for editorial clarity.

## Ask the linguist

Ask whether the distinct stem names represent one shared multi-region stem class for this entry. Include the entry ID, alternate IDs, and stem-name IDs.

## Update

No single typed action consolidates per-cell alternates automatically. Use `compose-batch` to create or reuse a multi-region `MoStemName` holding the union of the regions, assign it to one retained alternate, and retire the redundant copies.

## Verify

Re-run the check and run a parser comparison across affected words to confirm that all approved readings are unchanged and the redundant alternate split is gone.

## Grounding

Black 2018 §3.7.1 explains stem names and their regions, allowing one stem name to cover multiple feature-structure regions.

- **[black-2018]** — H. Andrew Black. 2018. “Introduction to Parsing.” SIL FieldWorks technical document, 12 April 2018. [Source](https://software.sil.org/fieldworks/help/technical-documents/). Describes stem names and multi-region feature structures used to condition stem allomorphs.
