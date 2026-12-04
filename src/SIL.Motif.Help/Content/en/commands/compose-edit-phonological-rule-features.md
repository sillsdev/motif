# Set rule features

Use this command to limit a regular rewrite rule by exception features, inflection classes or category. It sets the exact set the word must carry for the rule to apply, the exact set it must not carry, and the categories it is limited to. An empty list clears a set; a set you leave out stays as it is.

```sh
motif compose-edit-phonological-rule-features --project language.fwdata --draft rule-features \
  --intent '{"rule":"<rule-id>","excludedFeatures":["<feature-id>"]}'
```

- `requiredFeatures`: the word must carry all of them. A rule that requires none applies to every word.
- `excludedFeatures`: the word must carry none of them.
- `inputCategories`: part-of-speech ids; the rule applies only to words of one of them or of a subcategory. An empty list admits every category. FieldWorks stores required categories only, so there is no excluded form; to keep a rule off one category, list the categories it should apply to (Black 2025, section 6.1.2.2.1).
- Each id in the two feature sets is an exception feature from the project's Exception Features list or an inflection class. A feature cannot be both required and excluded. Excluding two or more inflection classes, or one class that has subclasses, is refused with `phonological-rule.excluded-classes-any-of`: HermitCrab excludes a word only when it carries every one of them, and a stem has one class. Exclude one exception feature the stems carry, or merge the classes.

Tag the stems first with `compose-edit-exception-features`. FieldWorks keeps a rule feature item for each feature a rule uses; the command creates it when it is missing. This is the principled way to make a sound change skip a few stems before you write a separate rule or a duplicate stem (Black 2025, section 6.1.2.2.2).

This shorthand addresses a regular rewrite rule with one right-hand side. For multiple outcomes, use [Edit a sound rule](cmd:compose-edit-phonological-rule) with a guarded complete `rightHandSides` sequence; set `requiredFeatures`, `excludedFeatures` and `inputCategories` separately within each outcome. The command stages operations in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal on words the rule should and should not change, then Finalize it for a person to review and Apply.
