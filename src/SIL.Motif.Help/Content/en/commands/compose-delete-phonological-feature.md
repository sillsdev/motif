# Delete a phonological feature

Deletes a closed phonological feature (and its symbolic values) that nothing refers to any more.

```sh
motif compose-delete-phonological-feature --project language.fwdata --draft cleanup \
  --intent '{"feature": "<feature-id>", "expectedName": "<current feature name>"}'
```

`feature` and `expectedName` are required and the intent is closed. `expectedName` must match the current name in any writing system, so a wrong or stale target is refused and nothing is staged. The command refuses, changing nothing, while any phoneme, natural class, phonological rule, or environment refers to the feature or any of its symbolic values, and names each referencing object. Remove those references first, in the same Draft or an earlier one.

In FieldWorks: Grammar, Phonology, Phonological Features, select the closed feature, Delete.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation. Nothing touches the live project until Apply.
