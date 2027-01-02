# Delete inflection value

Deletes one symbolic value of a closed morphosyntactic inflection feature that nothing refers to any more, leaving the feature and its other values intact.

```sh
motif compose-delete-inflection-feature-value --project language.fwdata --draft cleanup \
  --intent '{"value": "<value-id>", "expectedName": "<current value name>"}'
```

`value` and `expectedName` are required and the intent is closed. `expectedName` must match the current name in any writing system, so a wrong or stale target is refused and nothing is staged. The command refuses, changing nothing, while any MSA, allomorph, template slot, stem name, inflection class, or category refers to the value, naming each referencing object. It also refuses to delete the last remaining value of a closed feature; use `compose-delete-inflection-feature` to delete the whole feature instead. Remove any references first, in the same Draft or an earlier one.

In FieldWorks: Grammar, Features, select the value inside the closed feature, Delete.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation. Nothing touches the live project until Apply.
