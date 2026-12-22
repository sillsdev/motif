# Affix slots and templates

Inflectional affixes occupy ordered positions on a word. A slot is one such position, owned by a category; a template arranges the slots of a category as prefix and suffix positions in the order speakers use them.

## What the work needs

- Keep one affix entry for one morpheme, with its prefix or suffix morph type, form and grammatical analysis. Do not make a new entry for each stem that takes the affix.
- Put an inflectional affix in a slot owned by the part of speech it applies to, then arrange slots in a template.
- Derivational affixes do not go in slots; they map a source category to a destination category.
- Mark a slot optional only when the position may truly be absent. Use separate templates only when forms have different required positions.

## Composers, in order

1. `compose-author-part-of-speech` when the category does not exist yet.
2. `compose-author-lexical-entry` for the affix itself, with an inflectional analysis.
3. `compose-author-affix-slot` creates the slot and can place existing inflectional affixes in it.
4. `compose-author-affix-template` arranges the slots in order.
5. `compose-edit-affix-slot`, `compose-edit-affix-template` and `compose-edit-inflectional-affix` revise slots, templates and which slots an affix fills: `compose-edit-affix-slot` also renames a slot, `compose-edit-affix-template` reorders its slots, and `compose-edit-inflectional-affix` moves an affix between slots.
6. `compose-change-affix-kind` changes an affix between inflectional, derivational and unclassified when the first call was wrong.
7. `retire-redundant-zero-affix` removes an empty affix that nothing uses.
8. `compose-retire-affix-slot` deletes a slot that no affix and no template uses; it refuses a slot still in use and names the users.
9. `compose-retire-affix-template` deletes a template, such as one emptied by a merge; its slots stay.
10. `compose-set-affix-max-apps` lets one affix apply more than once in a word (a doubled extension, a repeated suffix). Use it instead of repeating a slot in a template, which stays refused. PanGloss honours the count; FieldWorks's own parser does not read it yet.

## Pitfalls

- Do not use one broad slot for affixes with different grammatical jobs.
- Avoid null affixes unless a position is genuinely marked by absence; they slow the parser (Black §4.1.1). A required slot with no affixes in it is treated as optional by the parser, so fill required slots, with a zero affix where the language has one.
- Editing a slot or template affects the affixes and templates that use it. Read the reported effects before finalizing.
- Check with words that should take each affix and words that should not, and confirm order and that required slots are filled.
