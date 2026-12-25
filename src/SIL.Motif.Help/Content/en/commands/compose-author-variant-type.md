# Add a variant type

Use this command to create an irregularly inflected variant type (`LexEntryInflType`) with inflection features and optional slots, for example for suppletive pronoun forms or irregular forms of "be".

```sh
motif compose-author-variant-type --project language.fwdata --draft variant-types \
  --intent '{"name":"Accusative irregular","ws":"en","abbreviation":"acc.irr","glossAppend":".ACC","features":[{"feature":"<caseId>","value":"<accId>"}]}'
```

The intent takes `name` and `ws`, and may also take `abbreviation`, `glossPrepend`, `glossAppend`, `parent` (an existing variant type under the Variant Entry Types list), `slots` (ids of inflectional affix slots), and `features` (an array of `{feature, value}` pairs using closed features in the project's morphosyntactic feature system).

- `name` must be unique among siblings in the target collection in `ws`.
- Each feature in `features` must appear at most once, and each value must belong to its feature.
- Once created, attach a new variant with `compose-author-variant-entry` or move an existing variant onto the type with `compose-link-variant`.

To inspect existing variant types, their slots and their features, run `motif query objects --project language.fwdata --where "class is variant_type" --select id,label,liblcm-class,parent,slots,features,uses`. To modify an existing irregularly inflected variant type in place, use `compose-edit-variant-type`.

The command stages operations in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
