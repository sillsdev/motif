# Edit an exception feature

Use this command to change the name, abbreviation or description of an existing exception feature without replacing it. The feature keeps its id, so every stem, affix and phonological rule that refers to it stays linked.

```sh
motif compose-edit-exception-feature --project language.fwdata --draft rename-feature \
  --intent '{"target":"<featureId>","ws":"en","expectedName":"no oblique doubling","name":"no consonant doubling","abbreviation":"no-cd","description":"Skips consonant doubling in oblique and plural stems."}'
```

The intent takes `target`, `ws` and `expectedName`, plus at least one of `name`, `abbreviation` and `description`.

- `expectedName` must match the feature's current name in `ws`.
- `name`, when given, must be non-blank and unique among the project's exception features in `ws`.
- `abbreviation` and `description` take an empty string to clear the field.
- Fields that already hold the requested value emit no operation.

To change which exception features a stem or inflectional affix carries, use `compose-edit-exception-features`. To remove a feature from its users or delete it, use `compose-remove-exception-feature` or `compose-delete-exception-feature`.

The command stages operations in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
