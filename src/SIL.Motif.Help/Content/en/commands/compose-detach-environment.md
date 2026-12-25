# Detach an environment

Takes one phonological environment off every stem or affix allomorph that holds it, in one Draft, and with `deleteEnvironment` deletes the environment too. Use it when an environment has many holders; `compose-edit-allomorph-condition` edits one allomorph's list.

```sh
motif compose-detach-environment --project language.fwdata --draft detach \
  --intent '{"environment": "<environment-id>", "expectedText": "/ _ [C]", "deleteEnvironment": true}'
```

`environment` and `expectedText` are required, `deleteEnvironment` defaults to false, and the intent is closed. `expectedText` must match the environment's current string or name, so a stale target is refused and nothing is staged.

The Dry Run lists each holder as kind, id and name, with the field it leaves (`phoneEnv`, `position` or both) and whether the allomorph keeps another environment. An allomorph whose only environment is removed holds none afterward, and an allomorph with no environment matches in every environment. The detach is not refused; the response lists each such allomorph again as a related object of kind `warning-matches-everywhere` (the CLI prints them under a Warning line), so read them before you Apply. With `deleteEnvironment` the deletion runs after every removal.

LibLCM holds an environment in three fields: `MoStemAllomorph.PhoneEnv`, `MoAffixAllomorph.PhoneEnv` and `MoAffixAllomorph.Position`. A phonological rule owns its contexts and holds no environment. Any other holder fails the whole command and is listed.

Refusal messages begin with a stable name:

- `environment-detach-not-found`: the id is not an environment of the phonological data; the message says to list environments with `motif query objects`.
- `environment-detach-stale`: the environment carries neither `expectedText` as its string nor as a name; the message gives the current text and says where to read it.
- `environment-detach-unused`: nothing holds the environment and `deleteEnvironment` is not set; pass it, or use `compose-delete-environment`.
- `environment-detach-unsupported`: a holder is of a kind this command cannot edit. The message lists each as kind, id and description; edit or delete them, then run it again.

In FieldWorks: for each allomorph, Lexicon Edit, Environments, remove the environment; then Grammar, Phonology, Environments, Delete.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation. Nothing touches the live project until Apply.
