# Show writing systems

`motif writing-systems --project <fwdata> [--json]` reads the current [Baseline](term:baseline)'s writing systems without opening the FieldWorks project. Before the first capture, it reports that no Baseline exists.

Each current vernacular and analysis list keeps FieldWorks' order and default. The response includes the id, name, abbreviation, requested default font family, verbatim feature string, direction, and each style's effective font, features and point size. A writing system in both lists appears once per membership; positions in JSON count from zero.

The command includes every project style; a missing style uses that writing system's effective Normal settings. Normal without a size uses FieldWorks' 10-point default. Sizes contain no window units or zoom.

For which FieldWorks style each part of the window uses and where to change its writing-system settings, see [Writing systems in the window](guide:writing-systems).

The font name is the project's request. The command reports saved settings and does not inspect installed fonts.

A script whose letters stand for a consonant and a vowel together (Tamil, Devanagari) cannot be a phoneme code, and the parser reads only the first vernacular writing system. Add a phonemic writing system (`compose-add-vernacular-writing-system`), fill it with `forms transduce`, and make it the default (`compose-set-default-vernacular`).

## Move a script project to a phonemic default

This takes two Drafts, because `forms transduce` plans against the project as it is now, so a person must apply the new writing system first.

1. Draft 1 adds the writing system; a person applies it.
   ```sh
   motif new --project language.fwdata --draft add-latin --label "Add the Latin writing system"
   motif compose-add-vernacular-writing-system --project language.fwdata --draft add-latin --intent '{"ws":"ta-Latn","name":"Tamil (phonemic)"}'
   motif proposal rationale <proposalId> --project language.fwdata --text "Adds ta-Latn so the grammar can be written in a phonemic script"
   motif finalize --project language.fwdata --draft add-latin
   motif dry-run --project language.fwdata <proposalId> --wait
   # a person runs: motif apply --proposal <proposalId> --project language.fwdata
   ```
2. Draft 2 fills and switches, and a person applies it after the Trial.
   ```sh
   motif new --project language.fwdata --draft to-latin --label "Make ta-Latn the default"
   motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter Tamil-Latin --write --draft to-latin
   ```
   Then rewrite the phoneme codes the converter got wrong (`compose-edit-phoneme`), stage `compose-set-default-vernacular` for `ta-Latn`, and last stage `compose-rewrite-environments` in the same Draft (`--intent '{"from":"ta","to":"ta-Latn"}'`), which needs `ta-Latn` already default and refuses any environment it cannot rewrite without guessing. The set-default step warns, with counts by kind, of any phoneme code, lexeme form, allomorph or wordform that still has no `ta-Latn` form, and about how many environments still look spelled in the old script, because the parser then fails on them; the environment count is what the rewrite step then rewrites, and it counts the same environments by the same segmentation. Write the Rationale, finalize, run `dry-run` and `trial`, then hand the Proposal to a person to apply.

