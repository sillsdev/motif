# Stem names: a stem form chosen by the word's inflection features

A stem takes one shape in some grammatical contexts and another in the rest, and sound does not explain which. Black's example is Orizaba Nahuatl, where the root is `neki` in the present but `nek` in the past, pluperfect, durative and special aspectuals; "this truncation of the final vowel does not appear to be phonologically conditioned. Rather, it is conditioned by the inflectional features of the word itself" (section 3.7.1, lines 3635-3665 of `docs/parser-help/workflow/sources/black-flex-conceptual-intro-fulltext.txt`). Black's text calls the tool a Stem Allomorph Label and notes the literature calls it a stem name (lines 3667-3669); Motif says stem name. This page is where it sits on the [mechanism ladder](guide:encoding/mechanism-ladder), rung 3. Use an environment instead when sound conditions the shape.

## What Black says a stem name is

- Each label is defined in a category, and has one or more sets of inflection features. The parser allows an allomorph tagged with it only when one of those sets is present in the word (lines 3669-3673).
- One set must hold all the features that go together. Features that exclude each other need one set each: the Nahuatl case needs four sets, one for each of its four contexts (lines 3674-3682).
- Tag only the special allomorph. The untagged allomorph is automatically barred from every set of the labels on the entry's other allomorphs (lines 3682-3701).
- Sub-categories inherit a label defined on their parent category, so define it on the highest category that needs it (lines 3707-3710).
- The label needs at least one inflectional template for the category whose slots hold affixes bearing the tested features, or the parser cannot constrain the allomorph (footnote a, lines 3731-3741).
- Use it for stem allomorphs only, not for affix allomorphs; derivational affixes may also require a particular label (lines 3744-3750). For affix allomorphs conditioned by features, see Black section 3.7.2 (line 3754).

## The workflow in Motif today

The steps are Black's figure 38 (lines 3703-3742), each mapped to the Motif verb that does it. Each verb stages operations in a Draft; Dry Run and Trial before Finalize; nothing touches the live project until Apply.

1. **Find what exists.** `motif query entries --where "stem-name exists" --select +forms` lists entries whose stem allomorph already carries a name, and each form shows its stem name (see [read the grammar](cmd:query%20subject)). `motif find-composer --subject stem-alternation` lists the verbs for this work and the pitfalls are in that subject's page.
2. **Make sure the features exist** (figure 38 step 1). Features and their values: `compose-author-inflection-feature`, then `compose-author-feature-value`; put them on the affixes that bear them with `compose-author-feature-structure` (see [feature-conditioned slots](guide:encoding/feature-conditioned-slots)). Without an affix in a template that supplies the tested feature, the name never matches.
3. **Create the stem name** (step 2): `compose-author-stem-name` (MCP `motif_add_stem_name`). Give the category, a name, and regions: one region for each mutually exclusive set of choices, each choice a closed feature and one of its values.
4. **Add the special allomorph** if the entry does not have it: `compose-author-alternate-form`.
5. **Tag it** (step 3): `compose-edit-stem-allomorph-stem-name`, with `expectedStemName` set to `null` for an allomorph that has none. This verb is CLI only; it is not exposed as an MCP tool. Leave the default allomorph untagged.
6. **Check an inflectional template exists** for the category (step 4), then Trial a form that takes the special shape, one that takes the default shape, and a form that should not parse.

To change a stem name later, `compose-edit-stem-name` (MCP `motif_edit_stem_name`) renames it, moves it to another part of speech, and adds or removes regions. To drop one nothing uses, `compose-delete-stem-name` (MCP `motif_delete_stem_name`); it refuses while an allomorph, a derivational affix or another stem name still uses the name, and lists them.

Issue 387 asks for one verb that does steps 2 to 5 together; it is open, so today the chain is six verbs for a stem whose project has no feature yet. A Trial of the chain may show every inflected word's Reading changing, because the affixes gained a feature: read the gains separately from real losses.

## When not to use one

- A form conditioned by the sounds around it takes an environment, not a stem name ([conditioned allomorphs](guide:encoding/conditioned-allomorphs)).
- A stem name binds an allomorph to word features. It does not bind a morphosyntactic analysis; see the recipe on the stem-alternation subject (`motif find-composer --subject stem-alternation`).
