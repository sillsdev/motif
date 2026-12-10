# Edit a compound rule

```sh
motif compose-edit-compound-rule --project language.fwdata --draft <name> \
  --intent '{"target":"<portableId>","expectedDisabled":false,"disabled":true}'
```

The closed intent names one existing endocentric or exocentric compound rule and at least one change. `expectedDisabled` and `disabled` go together: `expectedDisabled` must match the value Motif reads while preparing the Draft (a stale value is refused), and `disabled` set to `true` turns the rule off or `false` turns it on again.

To limit which stems may stand as a member, give `leftExceptionFeatures` or `rightExceptionFeatures`: the exact set of exception feature ids that member requires (a stem needs at least one, as in FieldWorks; see Black 2.2.6). The set replaces the member's current one, and an empty list removes the restriction. `resultInflectionClass` sets the inflection class the compound takes, and `"clearResultInflectionClass":true` removes it. An unknown feature or a class that does not belong to the category the compound has is refused with the same codes as `compose-author-compound-rule` (`compound-rule.invalid-exception-feature`, `compound-rule.invalid-inflection-class`). A feature staged earlier in the same Draft can be named. The compose step advises (`compose.compound-feature-no-stem`) when no stem in a member's category carries any of its features.

To retarget a member, give `leftPartOfSpeech` or `rightPartOfSpeech`: the category that member's stems must have (its subcategories match too). The member's exception features stay as they are. The Dry Run warns for each retargeted member with the rule's name, the category before and after, and what the change did to the member: an inflection class, feature or slot the member lost, or still holds although the new category and its ancestors do not carry it. When the member is the compound's own category (the head, with no override or result category), it also warns if the result inflection class no longer belongs to that category, and if the rule now joins the same categories as another rule. None of these stops the edit; set the result class in a following intent with `resultInflectionClass`. A category that is not a part of speech is refused with `compound-rule.invalid-category`. `compose-edit-compound-rule` can change the category of a member (left or right) with these two fields; it does not change the category the compound itself takes (an exocentric rule's result, or an endocentric rule's overriding category). To retag the stems of a lexical entry, see `compose-set-stem-part-of-speech-by-query`. To delete a rule use `compose-delete-compound-rule`.

To let the rule's non-head carry affixes (a noun-noun compound whose second member keeps its class prefix), give `inflectBeforeCompounding` (a non-final inflectional template may apply to the non-head first; FieldWorks LT-22721) or `deriveBeforeCompounding` (derivational affixes may; sillsdev/machine#676) as `true` or `false`. Both are off unless set, and a value the rule already holds stages nothing. They are stored as attributes of `CompoundRules/CompoundRule[@guid]` in the project's parser settings, beside the rule's `maxApps`. FieldWorks stores neither and ignores them. PanGloss (the release this build pins) reads them but does not act on them yet: it parses the rule with both options off and reports the import warning `grammar.compound-rule.before-compounding-not-honoured`, so the Dry Run and a Trial show no change from them. Turning one on gives the advisory `compose.compound-before-compounding-not-honoured`, and the Dry Run and a Trial list that warning as dropped grammar on the rule. Values are exactly `true` or `false` in the settings (PanGloss reads `1` or `True` as false); a project holding another value is refused when the rule is edited. Set one only when the grammar lead is ready to run on a PanGloss that honours it. `query objects` shows both as `inflect-before-compounding` and `derive-before-compounding`.

FieldWorks compound rules can accept any two stems, so a rule that builds non-words can be switched off here. Turning it off removes every word it builds, real compounds included, so test known compounds before and after.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and compare bounded before and after Trials with the same words. Review the after Report; only a person can Apply a Proposal.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.

## When not to use this

- It edits an existing compound rule and builds nothing; to create one use `compose-author-compound-rule`; it cannot repair a rule that builds the wrong words.
- Turning a rule off removes real compounds too, so Trial known compounds first and ask the linguist before switching one off.
