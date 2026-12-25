# Edit a variant type

Use this command to edit an existing irregularly inflected variant type (`LexEntryInflType`) in place while keeping its id and every variant linked to it.

```sh
motif compose-edit-variant-type --project language.fwdata --draft edit-variant-type \
  --intent '{"target":"<variantTypeId>","ws":"en","expectedName":"Accusative irregular","features":[{"feature":"<caseId>","value":"<accId>"}],"slots":["<slotId>"]}'
```

The intent takes `target`, `ws` and `expectedName`, plus at least one of `name`, `abbreviation`, `glossPrepend`, `glossAppend`, `slots` and `features`.

- `expectedName` must match the variant type's current name in `ws`.
- Empty strings clear `abbreviation`, `glossPrepend` or `glossAppend`.
- `slots` and `features` replace the full set on the variant type; an empty array clears them.
- Fields that already hold the requested value emit no operation.

To inspect existing variant types, their slots and their features, run `motif query objects --project language.fwdata --where "class is variant_type" --select id,label,liblcm-class,parent,slots,features,uses`. To create a new irregularly inflected variant type, use `compose-author-variant-type`. To move an existing variant to a different variant type, use `compose-link-variant`.

The command stages operations in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
