# Author a dictionary entry

Use this command to add a stem or an affix the project does not have yet. One call stages a complete entry: its lexeme form, its senses, the grammatical info the parser needs to use it and, for a complex form, the links to its parts.

```sh
motif compose-author-lexical-entry --project language.fwdata --draft new-words \
  --intent '{"form":"kitabu","formWs":"sw","morphType":"<stem-morph-type-id>","gloss":"book","analysisWs":"en","definition":"a bound set of written pages","msa":{"kind":"stem","category":"<noun-id>","inflectionClass":"<class-7-8-id>"}}'
```

`form` is the lexeme form in the vernacular writing system `formWs`, without the hyphens FieldWorks shows on affixes. `morphType` is the id of an existing morph type such as stem, root, prefix or suffix. `gloss` and the optional `definition` are in the analysis writing system `analysisWs`.

`msa` is the grammatical info (in FieldWorks, the morphosyntactic analysis). Its `kind` must suit the morph type: `stem` for a stem or root, and `inflectional`, `derivational` or `unclassified` for an affix. `category` is the part of speech; a derivational affix also needs `toCategory`, the part of speech of the word it makes, or `null` when it keeps the class of its base (the Dry Run says so). An inflectional affix can name existing `slots` of its category or a category above it, and a stem can name an `inflectionClass`, such as a noun class, and `exceptionFeatures`, a list of existing exception features the analysis carries (the same rules as in `compose-add-morphosyntax-analysis`; a repeated id or an id that is not one of the project's exception features is refused, and only a stem takes them).

Use `fromPartsOfSpeech` on a stem analysis only when `morphType` is a clitic (`proclitic`, `enclitic` or `clitic`) to set FieldWorks' Attaches to Categories (`MoStemMsa.FromPartsOfSpeechRC`) at creation time. It lists existing parts of speech the clitic may attach to; empty lists, repeated ids, non-clitic morph types (`clitic-attachment.not-clitic`) and ids that are not parts of speech in the project (`clitic-attachment.invalid-category`) are refused. Use `compose-edit-clitic-attachment` to change the set on an existing clitic entry.

Use `inflFeats` when an inflectional affix marks a feature value on the word, such as a genitive suffix with case GEN, or when a stem carries one, such as its noun class (on a stem they are written as its MsFeatures); otherwise leave it out. Only closed features are taken, not one nested in a complex feature. It is a list of `{"feature":"<closed-feature-id>","value":"<value-id>"}` pairs; find those ids with `motif query objects --project <fwdata> --where "class is inflection_feature" --select id,label,members`. An unknown feature is refused with `inflection.unknown-feature` and a value that is not the feature's own with `inflection.unknown-feature-value`, each naming the id; a repeated feature, or `inflFeats` on a derivational or unclassified msa, is refused.

An inflectional affix can also be restricted. `inflectionClasses` lists existing inflection classes of the affix's category or a category above it, and its form then attaches only to stems of those classes; leave it out for no restriction. A derivational affix uses `compose-edit-derivational-affix-restriction` to set its From Inflection Class and From Exception Features on the grammatical info; inflection classes on its form do not restrict its derivational analysis. `environments` lists existing phonological environments the form occurs in, for a stem or an affix. Empty lists, repeated ids and a stem's `inflectionClass` on an affix are refused.

For several meanings, give `senses`, a list of `{"gloss":"...","definition":"..."}` objects, in place of `gloss` and `definition`. All of them share the one `msa`.

## A derived word with its own meaning

A meaning the parts do not predict is recorded as a complex-form entry linked to those parts. Give `components`, the ids of the entries or senses in word order; an affix is allowed, derivational or inflectional, such as a noun-class prefix.

```sh
motif compose-author-lexical-entry --project language.fwdata --draft new-words \
  --intent '{"form":"constitution","formWs":"en","morphType":"<stem-morph-type-id>","analysisWs":"en","senses":[{"gloss":"founding law"},{"gloss":"physical make-up"}],"msa":{"kind":"stem","category":"<noun-id>"},"components":["<constitute-id>","<ion-suffix-id>"],"abstract":true}'
```

- `abstract` is required. Use `true` when the grammar already builds the word from these parts: the entry records the meaning, the parser does not read its form, and the word is not analysed twice. Use `false` when no rule builds it, so the parser must read this form.
- `complexFormType` is the id or name of a complex form type; without it, Derivation.
- `primary` names the component the word is listed under; without it, the only stem among the components. With no stem, or more than one, name it. A Derivation is shown under its primary component only; another type under all of them.

The morph type cannot be root or bound root. When an entry already has the same components in the same order, the new one is composed with a `compose.same-components-entry` advisory that names it. An abstract entry is never refused as a duplicate, and an entry whose lexeme form is abstract repeats nothing, because the parser reads neither.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.

Every id can belong to something an earlier command added to the same Draft, such as a new part of speech. The command returns the new entry's operations and created entity ids for later calls. Dry Run and Trial the Draft on affected words, revise it, then Finalize it for a person to review and Apply.

A derivational affix's composed summary lists a `Derivation: From -> To` line naming both categories, so a swapped pair shows at once, and its Dry Run warns when the project has no stem, subcategory stem or derivation that makes the From category, or when nothing takes the To category (or a subcategory) as input, which usually means the categories are the wrong way round.

A new entry whose whole analysis an existing entry already has is refused with `author-lexical-entry.duplicate`, because the parser would read each of its words twice. The whole analysis is the form, morph type, gloss (any one of them, when there are several senses), category (and the category a derivational affix makes), slots, inflection class, `exceptionFeatures`, `inflFeats`, `inflectionClasses` and `environments`. The refusal names every such entry and where it is: the project, a Draft or a Proposal. When a Draft or Proposal not yet applied holds it, the refusal's details carry `pendingProposal` (its id) and `withdrawCommand` (`withdraw --proposal <id> --project <fwdata>`); withdraw it to compose the entry again. To add a meaning, use `compose-add-sense` on that entry; to author a different morpheme, change the gloss or one of those parts. An entry that shares the form, morph type, category and gloss but differs in a slot, class, feature or environment is composed, and the response carries a `compose.near-duplicate-entry` advisory naming the entry it nearly repeats and what differs; check that it is meant. Features count only when the new entry states them: a stem that states no `inflFeats` is compared without them, so when the rest of its analysis matches, it is refused as a duplicate, also when the existing entry has features.

## When not to use this

- For an affix, choose an inflectional or derivational MSA, not unclassified, which attaches without restriction; only an inflectional one fills an inflectional slot.
- Do not create an entry per stem that takes the same affix; one affix entry serves them all.
- For another form of an existing entry, use `compose-author-alternate-form`.
