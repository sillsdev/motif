# Show writing systems

`motif writing-systems --project <fwdata> [--json]` reads the current [Baseline](term:baseline)'s writing systems without opening the FieldWorks project. Before the first capture, it reports that no Baseline exists.

Each current vernacular and analysis list keeps FieldWorks' order and default. The response includes the id, name, abbreviation, requested default font family, verbatim feature string, direction, and each style's effective font, features and point size. A writing system in both lists appears once per membership; positions in JSON count from zero.

The command includes every project style; a missing style uses that writing system's effective Normal settings. Normal without a size uses FieldWorks' 10-point default. Sizes contain no window units or zoom.

For which FieldWorks style each part of the window uses and where to change its writing-system settings, see [Writing systems in the window](guide:writing-systems).

The font name is the project's request. The command reports saved settings and does not inspect installed fonts.

A script whose letters stand for a consonant and a vowel together (Tamil, Devanagari) cannot be a phoneme code, and the parser reads only the first vernacular writing system. Add a phonemic writing system (`compose-add-vernacular-writing-system`), fill it with `forms transduce`, and make it the default (`compose-set-default-vernacular`).

## Move a script project to a phonemic default

This is the one route page for the whole switch. It takes two Drafts, because `forms transduce` plans against the project as it is now, so the new writing system must be applied first. Examples use Tamil (`ta`) and a phonemic Latin writing system (`ta-Latn`). Every step names what it checks and the refusal to expect. The other pages ([add a writing system](cmd:compose-add-vernacular-writing-system), [fill forms by converting](cmd:forms%20transduce), [merge a phoneme](cmd:compose-merge-phoneme), [set the default](cmd:compose-set-default-vernacular), [rewrite environments](cmd:compose-rewrite-environments), [retire a phoneme](cmd:compose-retire-phoneme)) keep each verb's own detail.

### Draft 1: add the writing system

1. Stage and finalize the add. It checks that the tag is a language tag. It adds `ta-Latn` at the end of the list and changes no form and no default.
   ```sh
   motif new --project language.fwdata --draft add-latin --label "Add the Latin writing system"
   motif compose-add-vernacular-writing-system --project language.fwdata --draft add-latin --intent '{"ws":"ta-Latn","name":"Tamil (phonemic)"}'
   motif proposal rationale <proposalId> --project language.fwdata --text "Adds ta-Latn so the grammar can be written in a phonemic script"
   motif finalize --project language.fwdata --draft add-latin
   motif dry-run --project language.fwdata <proposalId> --wait
   ```
2. A person applies it, with no `--force` and no Trial: a Draft that only adds writing systems changes nothing the parser reads, so Apply needs no Correctness Assessment. It still needs the bound Dry Run above (`apply.dry-run-missing` otherwise).
   ```sh
   motif apply --proposal <proposalId> --project language.fwdata
   ```
   Capture a fresh Baseline after the Apply (`motif baseline capture --project language.fwdata`) so the next Dry Run reads the project with `ta-Latn`.

### Draft 2: fill, fix the codes, switch, rewrite, retire

3. Open the Draft.
   ```sh
   motif new --project language.fwdata --draft to-latin --label "Make ta-Latn the default"
   ```
4. Fill the forms by converting. Read the counts first without `--write`. A script whose letters carry an inherent vowel needs your own ICU rules (`--converter-rules <file>`; print the shipped Tamil pair with `motif forms transduce --print-example tamil-words` and `tamil-codes`), and `--kinds` lets the phoneme codes take their own rules in a second pass. It checks that `ta-Latn` is a current vernacular writing system, that the converter compiles, and, for a wordform, that the result is not a form another wordform holds. Expect a form counted as failed and not staged: a converter result that is empty (the pulli) or a duplicate wordform.
   ```sh
   motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter-rules tamil-words.rules --kinds lexeme,allomorph,wordform --write --draft to-latin
   motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter-rules tamil-codes.rules --kinds phoneme-code --write --draft to-latin
   ```
   Environments are one string each, so this step does not convert them; step 8 does.
5. Merge the phonemes that now share a code. A Tamil vowel sign and its independent vowel both convert to the same bare vowel, so each pair is one phoneme with two codes. Put one `{"verb":"compose-merge-phoneme","intent":{"source":"<sign id>","target":"<vowel id>"}}` per pair in the `intents` array of a JSON file and stage them together. It checks that both phonemes are in the first phoneme set and that no spelling belongs to a third phoneme. Refusals begin `phoneme-merge-code-conflict`, `phoneme-merge-insert-twice` or `phoneme-merge-unsupported-use`. The Dry Run lists `newlyMetRules` and `uncheckedRules` to judge by hand. Fix a code the converter got wrong with `compose-edit-phoneme` instead.
   ```sh
   motif compose-batch --project language.fwdata --draft to-latin --intents merges.json
   ```
6. Make `ta-Latn` the default. This is the preflight. It refuses, listing each offender with the verb that fixes it, in two cases. `ws.set-default.phoneme-no-code`: a phoneme has no `ta-Latn` code and either a natural class, rule or affix process uses it (give it a code with `compose-edit-phoneme`, or merge it with `compose-merge-phoneme`) or nothing uses it at all (retire it with `compose-retire-phoneme` before this step, or merge it). `ws.set-default.code-collision`: two phonemes, or a phoneme and a boundary marker, have the same code after NFD (`compose-merge-phoneme` if one sound, `compose-edit-phoneme` to respell). A code that is only the dotted circle counts as no code. A phoneme with no `ta-Latn` code that only environment strings use is allowed, because step 7 removes the code from the environments and step 8 removes the phoneme. The reply also warns with counts by kind of lexeme forms, allomorphs and wordforms with no `ta-Latn` form, and how many environments still hold old-script text; the warning is not a refusal, and the environment count is what step 7 rewrites.
   ```sh
   motif compose-set-default-vernacular --project language.fwdata --draft to-latin --intent '{"ws":"ta-Latn"}'
   ```
7. Rewrite the environments, dropping a code that has no phonemic segment (the pulli). It needs `ta-Latn` already default, so it follows step 6 (`environment-rewrite-not-default` otherwise). It checks that every literal in every environment is a phoneme code, that each phoneme found has a `ta-Latn` code, that each dropped code belongs to a phoneme in `ta`, and that dropping leaves no side empty. One refusal stops the whole Draft: `environment-rewrite-refused` gives the count and the first three, and `--json` lists every environment with its reason in `detail.environments[]`; `environment-drop-unknown-code` and "dropping leaves an empty context" name the code or environment.
   ```sh
   motif compose-rewrite-environments --project language.fwdata --draft to-latin --intent '{"from":"ta","to":"ta-Latn","drop":["்"]}'
   ```
8. Retire the phoneme that has no `ta-Latn` code (the pulli). Without `dropReferences` it refuses while anything uses the phoneme: `phoneme.retire-in-use` lists each user (kind, id, text), and `compose-merge-phoneme` folds a used phoneme into another instead. With `"dropReferences": true` it stages the removal from every user ahead of the phoneme's own deletion, so the Dry Run shows each one: a natural class that lists the phoneme loses the member, a regular rule is edited without the phoneme in its input, output, left and right contexts, a rule whose whole input or whole output is the phoneme is deleted, and an environment is rewritten without the phoneme's codes, as step 7's `drop` does. The reply lists every rule, environment and natural class it changes as `rule-drops`, `rule-deletions`, `environment-drops` and `natural-class-drops` related objects, each with its text before and after (a deleted rule lists its text before); dropping can widen or alter what a multi-item input or output, or a context that still holds other segments, matches, so judge each one. It refuses and stages nothing with `phoneme.retire-drop-refused`, listing each object (kind, id, reason), when a removal would leave a rule's context, one side of an environment, or a natural class with no members empty, when a rule cannot be read back, or when the use is in an affix process; an emptied natural class is refused with the rules and environments that use it. `phoneme.not-in-inventory` means the phoneme is not in the first phoneme set.
   ```sh
   motif compose-retire-phoneme --project language.fwdata --draft to-latin --intent '{"phoneme":"<pulli id>","dropReferences":true}'
   ```
9. Write the Rationale, finalize, and read the Dry Run (`motif dry-run --project language.fwdata <proposalId> --wait`) and Trial (`motif trial --project language.fwdata <proposalId> --wait`). Compare the parse of the same words before and after by wordform; the converted words are different strings, so compare the counts of words that parse, not their text.
10. A person applies the Proposal. Apply needs a Correctness Assessment from the Trial, or `--force` for a reason a person accepts; without one it refuses with `apply.not-ready` naming what is missing.
    ```sh
    motif apply --proposal <proposalId> --project language.fwdata
    ```
11. Capture a fresh Baseline and run the check: `motif baseline capture --project language.fwdata`, then `motif grammar check --project language.fwdata`. The parser reads only `ta-Latn` now, so a phoneme, class or rule it could not build from it shows in the check.

## After the switch: which allomorphs were written with which script

`forms transduce` adds `ta-Latn` and leaves the Tamil-script alternative in `ta`, so the old spelling is still readable after the Draft is applied, and a merge of dependent vowel signs with independent vowels does not lose which an allomorph was written with. `query entries` reads a form in a named writing system with `form@<ws>`, to select and to filter, and `+forms@<ws>` lists each allomorph with its id, kind, environments and its form in that writing system:

```sh
# the suffixes with an allomorph written with a dependent sign (U+0BBE..U+0BCD) after a consonant
motif query entries --project language.fwdata --where 'morph-type is suffix and form@ta ~ "[\u0B95-\u0BB9][\u0BBE-\u0BCD]"' --select id,headword,+forms@ta --format jsonl --out dependent.jsonl
# the suffixes with an allomorph written with an independent vowel (U+0B85..U+0B94)
motif query entries --project language.fwdata --where 'morph-type is suffix and form@ta ~ "^[\u0B85-\u0B94]"' --select id,headword,+forms@ta
```

The pattern is the project's own class (it is the regular expression language of `~`; write the characters or `\uXXXX` escapes). Each row's `forms[]` carries one allomorph per item, so the lane classifies by each `forms[].form` and keeps `forms[].id` and `environments` as the rule context. Add `--at baseline` (the default) or `--at file:<fwdata>` to read a state; a project with no `ta` text on a form returns nothing for it, and `form@ta` names a writing system the project has or is refused. This reads only; it does not change what the merge or `forms transduce` writes.
