# Add Required Features

Stages an empty Required Features structure on one ordinary affix allomorph in a Draft. FieldWorks shows this as **Required Features**, on the lexeme form or an alternate form. The closed input is `{ "allomorph": "<form ID>" }`; the form may already exist or have been staged earlier in the Draft. Nothing touches the live project until Apply.

Use the returned structure ID with [Author feature value](cmd:compose-author-feature-value), supplying `featStruc`, a morphosyntactic `feature` and its `value`. Required Features select this allomorph by the grammatical features of the stem it attaches to. They work on allomorphs of derivational affixes too: two prefix forms requiring transitive and intransitive respectively select matching stems and reject stems bearing the other value or no value for that feature (`RealParserAllomorphGateTests`). Because the parser checks allomorph Required Features by subsumption, a stem without a value for the required feature fails to match — unlike a whole affix's grammatical features, which unify with an unspecified stem.

This command preserves an occupied structure, even if it is empty, and refuses to replace it. It accepts ordinary affix allomorphs; a stem form or an affix process is a different LibLCM class. It imposes no restriction on the entry's grammatical info kind. Required Features are distinct from the whole affix's [grammatical features](cmd:compose-author-feature-structure) and from [inflection classes on an affix form](cmd:compose-edit-affix-inflection-classes).

Run a Trial with expected and excluded combinations before Finalize. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the source on the staged operation.
