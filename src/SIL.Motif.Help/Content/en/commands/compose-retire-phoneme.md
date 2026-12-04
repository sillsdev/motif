# Remove a phoneme nothing uses

Use this command to delete a phoneme that no environment, natural class, rule or affix process uses, such as a Tamil pulli once its environments are rewritten or dropped. A phoneme something uses is not removed by default and nothing is rewritten on the way: the command refuses and lists every user. Add `dropReferences` to stage the removal of the phoneme from every user first (below), or use `compose-merge-phoneme` to fold a used phoneme into another instead.

```sh
motif compose-retire-phoneme --project language.fwdata --draft sounds \
  --intent '{"phoneme":"<phoneme-id>"}'
```

The intent has `phoneme` and the optional `dropReferences`. To remove several, put one intent per phoneme in a `compose-batch` call.

A phoneme is used by a natural class that lists it, a rule or affix process context that names it, an inserted-phonemes step, a typed environment context, or an environment whose text writes any of its codes in any writing system. The last is found by reading the text as codes, the way `compose-rewrite-environments` does, so a code that only an environment string writes still counts.

## dropReferences

`"dropReferences": true` stages the removal as visible operations, ahead of the phoneme's own deletion, so the Dry Run shows each one:

- A natural class that lists the phoneme loses the member.
- A regular rule is edited as `compose-edit-phonological-rule` would edit it, without the phoneme in its input, output, left and right contexts.
- A rule whose whole input or whole output is the phoneme is deleted, as `compose-delete-phonological-rule` would, since nothing is left to match or produce.
- An environment is rewritten without the phoneme's codes, as `compose-rewrite-environments` `drop` does, keeping its typed contexts in step.

Dropping can change what a rule or environment matches or produces: a phoneme taken out of a multi-item input or output, or out of a context that still holds other segments, widens or alters it. The reply therefore lists every rule, environment and natural class it changes as `rule-drops`, `rule-deletions`, `environment-drops` and `natural-class-drops` related objects, each with its text before and after (a deleted rule lists its text before), so a person can judge each one before the Proposal is Finalized. For each natural class that loses the phoneme, every rule that uses the class is also listed as a `class-user-rule` related object, with the class's members before and after in `where`.

The command refuses, stages nothing, and lists each object (kind, id, reason) when a removal would leave a rule's context, one side of an environment, or a natural class with no members empty; when a rule cannot be read back; or when the use is in an affix process or another place it cannot edit. An emptied natural class is refused with the rules and environments that use it. Fix each listed object, or retire it, and run the command again.

Refusals carry a code, a `next` step and `detail.objects[]` (kind, id, text):

- `phoneme.retire-in-use`: something uses the phoneme. The detail lists each user as kind, id and text, so you can repoint or remove each one first.
- `phoneme.retire-drop-refused`: `dropReferences` could not remove the phoneme from every user; the detail lists each object that blocks it and what to do.
- `phoneme.not-in-inventory`: the phoneme is not in the first phoneme set.

The command stages one removal in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
