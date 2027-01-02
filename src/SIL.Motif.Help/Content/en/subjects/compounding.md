# Compounding

A compound joins two stems into one word. FieldWorks allows it through compound rules, and a rule it creates by default can accept any stem followed by any stem, so it can build words the language does not have.

## What the work needs

- Check whether the language really compounds the way the rule says. A rule that is too general makes many non-words; count a sample of the words it builds before keeping it.
- Turn off a rule that accepts more than the evidence supports, instead of deleting it, so it can be switched back on.
- If the language does compound, the rule's left and right members and its head decide what it accepts. `compose-author-compound-rule` creates a rule from its two member categories, its head and its result category; Motif can also turn a rule off or on and restrict an existing rule's members. It can also limit each member to stems that carry an exception feature, state a member's closed inflection features (`leftFeatures`, `rightFeatures` on `MoStemMsa.MsFeaturesOA`, read by PanGloss on an endocentric non-head member per divergence 142; not read by FieldWorks' HCLoader yet), and give the compound an inflection class. A word holds two stems and a rule applies once unless the project says otherwise. `LinkerOA` is not read by FieldWorks or PanGloss, and LibLCM has no stem-name field on a compound rule member.

## Composers, in order

1. `compose-author-compound-rule` creates an endocentric rule (one member heads it, and the right member does unless you say left) or an exocentric rule (you name its result category). It joins any stem in the left category to any stem in the right, and subcategories match too, unless you give `leftExceptionFeatures` or `rightExceptionFeatures`: a stem then stands as that member only when it carries at least one of the listed exception features. `resultInflectionClass` gives the compound an inflection class, so affixes of that class attach to it. `maxApps` lets an endocentric rule apply more than once in a word. Use these rather than a second, compound-only copy of a stem.

2. `compose-edit-compound-rule` turns one compound rule off or on (give the rule's id, the Disabled value you read, and the one you want), retargets the left or right member's category (`leftPartOfSpeech`, `rightPartOfSpeech`), sets or clears each member's exception features and the compound's inflection class, and lets the non-head carry affixes (`inflectBeforeCompounding`, `deriveBeforeCompounding`; off by default; each can make parsing that grammar slower, and a screen then answers `undecided`) and sets how many times an endocentric rule may apply (`maxApps`), on a rule that already exists. `compose-delete-compound-rule` deletes a rule; its Dry Run lists what refers to it.

3. `compose-set-no-default-compounding` turns the parser's built-in default compounding off or on for the whole project. Use it when the language has no compound rules and the parser still accepts words that join two stems.

4. `compose-set-max-roots` sets how many stems one word may hold, 2 unless the project says otherwise. A compound of three stems needs at least 3, and a `maxApps` of 2 as well when one rule makes both joins.

`compose-author-compound-rule` is offered by default because a grammar cannot compound without it, while turning a rule off is an advanced switch.

## Pitfalls

- The parser compounds by default even when the project has no compound rules at all; turning that off removes every word built that way, so test known compounds before and after.

- Turning a rule off removes every word it builds, including real compounds. Test known compounds before and after.
- A new Assessment is needed to see the effect on the words the parser accepts; compare it with the one taken before the change.
