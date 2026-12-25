# Delete a stem name

Delete one stem name, with the regions it owns, once nothing uses it. FieldWorks (Grammar, the category, Stem Names, Delete) deletes a stem name even while it is used and silently clears the references; Motif refuses instead and lists the users, so an agent never clears them behind the linguist.

```sh
motif compose-delete-stem-name --project language.fwdata --draft drop-stem-name \
  --intent '{"target":"<stem-name-id>","expectedName":"<current stem name>"}'
```

Both fields are required and the intent is closed. `expectedName` must match the stem name's name in some writing system, so a wrong or changed target is refused with `inflection.stem-name-changed` and nothing is staged. The same name check runs again when the Proposal is applied, so a stem name renamed after the Dry Run is refused then too.

The command refuses with `inflection.stem-name-in-use` while a stem allomorph carries the stem name (`MoStemAllomorph.StemName`), a derivational affix analysis takes it as its From stem name (`MoDerivAffMsa.FromStemName`), or another stem name names it as its default stem (`MoStemName.DefaultStem`). The message gives the count and the first ten users as kind, id and text, and the failure detail carries them as `users`. Point each at another stem name or clear it first: `compose-edit-stem-allomorph-stem-name` for allomorphs, `compose-edit-derivational-affix-restriction` for derivational affixes. Nothing is cleared for you. The check runs again when the Proposal is applied, so a use added after the Dry Run is refused too.

The Dry Run lists the stem name and how many regions go with it. A stem name no allomorph carries restricts nothing, so deleting it changes no parse; run a Trial on a few inflected words anyway. To keep the stem name and change where it applies, use `compose-edit-stem-name`.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation. Finalize the Draft and review the Dry Run; nothing touches the live project until Apply.

## When not to use this

- A stem name that is only the wrong shape: change its regions or its name with `compose-edit-stem-name`.
- A stem name that some allomorph still needs: leave it, or move those allomorphs to another stem name first.
