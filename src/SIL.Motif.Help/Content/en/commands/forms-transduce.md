# Fill forms by converting

```sh
motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter Tamil-Latin
motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter Tamil-Latin --write --draft transduce-tamil
```

```sh
motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter-rules tamil-words.rules --kinds lexeme,allomorph,wordform --write --draft transduce-words
motif forms transduce --project language.fwdata --from ta --to ta-Latn --converter-rules tamil-codes.rules --kinds phoneme-code --write --draft transduce-codes
```

FieldWorks converts once and stores the result (Bulk Edit, Transduce); the parser never converts. This does the same: for every lexeme form, allomorph, phoneme code and wordform that has a form in `--from`, it converts it with an ICU transliterator id such as `Tamil-Latin` and fills `--to`, a vernacular writing system the project already has (add it with `compose-add-vernacular-writing-system` and Apply first). The converter is forward only and gives the same output for the same input, in NFC.

Without `--write` nothing is written: it prints filled, skipped and failed counts by kind of form, and the first conversions, so you can read them before staging. A form is skipped when the target already holds text (kept unless `--overwrite`) or already equals the result. It fails when the converter gives nothing for a source form, and, for a wordform, when the result is text that another wordform already holds or another write of the run gives (two wordforms may not share a form; merge them in FieldWorks first). A failed form is not staged. A wordform with no stored `--to` form is one this fills. Examples are at most 20 of each outcome of each kind, and `--write` does not list every write either.

`--write --draft <name>` stages the writes in that Draft (the full MCP profile has the same step as `motif_transduce_forms`). It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and Trial; nothing touches the live project until Apply. The steps before and after this one (merge, set the default, rewrite environments, retire) are in [writing systems](cmd:writing-systems).

Environments are not converted here: in the same Draft, after the default is switched, run `compose-rewrite-environments`. A phoneme code converted from a consonant with an inherent vowel (for example க gives `ka`) must be rewritten when the phoneme is the bare consonant.

## Custom rules and kinds

An ICU id such as `Tamil-Latin` works on each string alone, so it prefixes a bare vowel sign with U+0314, puts an apostrophe between a geminate nasal's halves (`am'mā`) and turns a phoneme code into consonant plus `a` (`ka`). `--converter-rules <file>` takes ICU transform rules instead, read as UTF-8 and compiled forward with ICU's `utrans_openU`, as FieldWorks' EncConverters "ICU Transliterator" does with custom rules. Give `--converter` or `--converter-rules`, not both. The rules may start with a built-in transform (`::Tamil-Latin;`) and follow it with rules of your own. ICU refuses rules that do not compile; the refusal gives ICU's line and offset and the text around the error. Output is NFC.

`--kinds lexeme,allomorph,phoneme-code,wordform` limits what converts; the others are not read, so a phoneme code can take its own rules in a second pass.

Provenance: the Draft stores the rules text itself in its intent, with its sha256, and its rationale names the hash and the kinds. The response and the dry run print the hash too, so a Trial or reviewer can see exactly what converted. The rules file is per call; the store keeps no named converter.

Worked example for Tamil, with a phonemic Latin target of bare consonants and a separate vowel phoneme for each vowel. The pulli only kills the inherent vowel, so a consonant with a pulli gives the bare consonant and the pulli gives nothing; a consonant with no sign gets an explicit `a`; a vowel sign gives its vowel. Two files, shipped inside Motif: `tamil-words` (for `lexeme,allomorph,wordform`) and `tamil-codes` (for `phoneme-code`, where a code is the bare consonant, so க is `k`, not `ka`). Print one with `motif forms transduce --print-example tamil-words > tamil-words.rules`; it reads no project. Words: அம்மா gives `ammā`, ை gives `ai`, ின் gives `iṉ`, கொண்டு gives `koṇṭu`, க gives `ka`, தமிழ் gives `tamiḻ`. The words file is:

```text
$sign = [\u0BBE\u0BBF\u0BC0\u0BC1\u0BC2\u0BC6\u0BC7\u0BC8\u0BCA\u0BCB\u0BCC\u0BCD];
\u0B95 } $sign → k ;     # a consonant before a sign or pulli: no inherent a
\u0B95 → ka ;            # a consonant alone: the inherent vowel, written out
\u0BBE → ā ;             # a vowel sign
\u0BCD → ;               # the pulli gives nothing
```

(one such pair per consonant; the full file has all of them). A form the rules turn into nothing, such as a lone pulli, counts as failed and is not staged. The `tamil-codes` file maps each vowel sign to the code of its independent vowel and the pulli to nothing, so a sign phoneme and its vowel share a code (`compose-merge-phoneme` folds the pair) and the pulli phoneme gets no `ta-Latn` code; then `compose-rewrite-environments` with `drop` removes the pulli from environments.

The MCP tool `motif_forms_transduce` takes `from`, `to`, `converter`, `converter_rules`, `kinds`, `overwrite`, `write`, `draft` and `guide` and returns the `--json` document.

With `--write`, an agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) must cite at least one Grammar Guide section: add `--guide <section-id>[,<section-id>...]` (MCP: the `guide` argument), or the call is refused with `guide.cite-required` and nothing is staged. A person may cite too, but need not.
