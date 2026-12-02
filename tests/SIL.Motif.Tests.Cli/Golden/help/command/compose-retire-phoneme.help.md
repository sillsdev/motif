# Remove a phoneme nothing uses

Use this command to delete a phoneme that no environment, natural class, rule or affix process uses, such as a Tamil pulli once its environments are rewritten or dropped. A phoneme something uses is never removed and never rewrites its users: the command refuses and lists every user. Use `compose-merge-phoneme` to fold a used phoneme into another instead.

```sh
motif compose-retire-phoneme --project language.fwdata --draft sounds \
  --intent '{"phoneme":"<phoneme-id>"}'
```

The intent has exactly `phoneme`. To remove several, put one intent per phoneme in a `compose-batch` call.

A phoneme is used by a natural class that lists it, a rule or affix process context that names it, an inserted-phonemes step, a typed environment context, or an environment whose text writes any of its codes in any writing system. The last is found by reading the text as codes, the way `compose-rewrite-environments` does, so a code that only an environment string writes still counts.

Refusal messages begin with a stable name:

- `phoneme-retire-in-use`: something uses the phoneme. The message lists each user as kind, id and text, so you can repoint or remove each one first.
- `phoneme-not-in-inventory`: the phoneme is not in the first phoneme set.

The command stages one removal in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
