# Create a compound rule

Create an endocentric or exocentric compound rule, which FieldWorks holds as a compound rule with a left member, a right member and, depending on the kind, a head or a result. The parser then accepts a stem in the left category followed by a stem in the right category as one word.

```sh
motif compose-author-compound-rule --project language.fwdata --draft <name> \
  --intent '{"kind":"endocentric","left":"<noun-category-id>","right":"<noun-category-id>"}'
```

- **Endocentric:** one member is the head and gives the compound its category. `head` is `right` unless you say `left`, as in FieldWorks. `result` is optional and, if given, overrides the head's category.
- **Exocentric:** neither member is the head, so `result` names the compound's category and `head` is not allowed.
- `left`, `right` and `result` are category (part of speech) ids; a member also matches stems in a subcategory. `name` is optional.

The rule is created enabled and appended after the project's existing compound rules. The Dry Run states it plainly, for example "endocentric: noun + noun makes a noun (the head's category); the right member is the head", and warns when no entry has a stem analysis in a member's category. The command refuses an unknown category and a rule the project already holds, in the project or earlier in the Draft. Review the Dry Run and compare Trials with known compounds before a person Applies the Proposal; the CLI and MCP both stage a Draft, and MCP cannot Apply it.

## Limiting the members and giving the compound a class

FieldWorks limits which stems may stand as a compound's members with exception features on each member, and gives the compound an inflection class on its overriding (endocentric) or result (exocentric) analysis; Black describes both in section 2.2.6 of the FieldWorks conceptual introduction.

```sh
motif compose-author-compound-rule --project language.fwdata --draft <name> \
  --intent '{"kind":"endocentric","left":"<noun-id>","right":"<noun-id>","leftExceptionFeatures":["<feature-id>"],"resultInflectionClass":"<class-id>"}'
```

- `leftExceptionFeatures` and `rightExceptionFeatures` name exception features from the project's Exception Features list. A stem stands as that member only when it carries **at least one** of the listed features. FieldWorks has no "excluded" list: to bar a stem, tag the stems that may compound and list that tag, so tag the allowed stems with `compose-add-exception-features` first.
- `leftFeatures` and `rightFeatures` state closed morphosyntactic inflection features (`[{"feature":"<feature-id>","value":"<value-id>"}]`) on the member's `MoStemMsa.MsFeaturesOA`. Each feature must come from the project's morphosyntactic feature system and appear at most once per member. PanGloss reads them on the **non-head** member of an endocentric rule to gate the rule and choose that member's stem-named allomorph (divergence 142, PanGloss#939); on a head member or either side of an exocentric rule PanGloss ignores them (`grammar.compound-rule.side-features-ignored`). FieldWorks' `HCLoader` does not read member `MsFeaturesOA` yet (LT-22942), and `export-hc-xml` refuses snapshots that set them. The Dry Run warns accordingly.
- `resultInflectionClass` is the inflection class the compound takes, so only affixes of that class attach to it. It must belong to the category the compound has (the result category, else the head member's) or an ancestor of it, and it is allowed on both kinds.
- The command refuses a feature that is not in the list (`compound-rule.invalid-exception-feature`) and a class that is unknown or belongs to another category (`compound-rule.invalid-inflection-class`). Two rules over the same categories are different rules when their features or class differ.

`maxApps` sets how many times a new endocentric rule may apply to one word, 1 (the default) to 9; an exocentric rule always applies once, so it is refused there (`compound-rule.max-apps-exocentric`). A word of three or more stems also needs the project's `maxRoots` raised with `compose-set-max-roots`.

This creates the rule only. It does not set a linker form (`LinkerOA`, which neither FieldWorks nor PanGloss reads), a member's own inflection class, or the rule's own To Exception Features, and LibLCM has no stem-name field on a compound rule member (use `leftFeatures` / `rightFeatures` to state the member's inflection features instead).

## When not to use this

- To turn an existing rule off or on, use `compose-edit-compound-rule`.
- A rule joins any two stems of its categories, so a broad one makes non-words; ask the linguist and trial known compounds first ([guide](guide:encoding/ask-the-linguist)).
