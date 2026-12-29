# Edit an inflection class

Use this command to change the name, abbreviation or description of an existing inflection class without replacing it. The class keeps its id, parent, subclasses and every stem, affix and rule that refers to it.

```sh
motif compose-edit-inflection-class --project language.fwdata --draft rename-class \
  --intent '{"target":"<classId>","ws":"en","expectedName":"Class A","name":"Animate stems","abbreviation":"anim","description":"Animate noun stems taking the animate paradigm."}'
```

The intent takes `target`, `ws` and `expectedName`, plus at least one of `name`, `abbreviation` and `description`.

- `expectedName` must match the class's current name in `ws`.
- `name`, when given, must be non-blank and unique within the owning part of speech in `ws`.
- `abbreviation` and `description` take an empty string to clear the field.
- Fields that already hold the requested value emit no operation.

To move a class under another parent or back to the top level, use `compose-edit-inflection-class-parent`. To create a new class, use `compose-author-inflection-class`. To delete an unused class, use `compose-delete-inflection-class`.

The command stages operations in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
