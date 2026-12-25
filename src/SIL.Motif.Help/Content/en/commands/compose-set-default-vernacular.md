# Set the default writing system

```sh
motif compose-set-default-vernacular --project language.fwdata --draft <name> \
  --intent '{"ws":"ta-Latn"}'
```

Moves one current vernacular writing system to the front of the list, keeping the others in their order. The parser and the phoneme inventory read the first one. `ws` must already be a current vernacular writing system; add it first with `compose-add-vernacular-writing-system` (in an earlier Draft, or earlier in this one).

A grapheme that stands for a consonant and a vowel together (a Tamil letter with its inherent a) cannot be a phoneme code, so a script like that is kept as a later vernacular writing system and a phonemic writing system, filled by `motif forms transduce`, is made the default.

The command stages one write in the Draft. It does not change the FieldWorks project; nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.

Before the switch, the command checks the phoneme inventory and refuses, listing every offender with the verb that fixes it:

- `ws.set-default.phoneme-no-code`: a phoneme has no code in the new default and a natural class, rule or affix process uses it, or nothing uses it at all. Give it a code with `forms transduce --kinds phoneme-code` or `compose-edit-phoneme`, merge it with `compose-merge-phoneme`, or remove an unused one with `compose-retire-phoneme`.
- `ws.set-default.code-collision`: two phonemes, or a phoneme and a boundary marker, have the same code in the new default after NFD, which the parser skips with `nfd-collision`. Merge them with `compose-merge-phoneme` if they are one sound, or respell one with `compose-edit-phoneme`.

A phoneme with no code in the new default that only environment strings use is allowed, because `compose-rewrite-environments` can drop its code only once the new writing system is the default; retire the phoneme after the rewrite.

The reply then counts by kind the lexeme forms, allomorphs and wordforms that have no form in the new default, and says about how many environments look spelled in another script, because the parser reads only the default writing system and fails on them. Run `forms transduce` earlier in the same Draft so the form counts read zero. The environment count is what `compose-rewrite-environments` rewrites in the same Draft, after this step. See [writing systems](cmd:writing-systems) for the whole route.
