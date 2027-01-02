# Edit an affix template

```sh
motif compose-edit-affix-template --project language.fwdata --draft <name> \
  --intent '{"target":"<portableId>","expectedPrefixSlots":["<id>","<id>"],"prefixSlots":["<id>","<id>"],"expectedSuffixSlots":[],"suffixSlots":[]}'
```

The closed intent names one existing affix template and gives its current and requested prefix and suffix orders, a guarded rename (`writingSystem`, `expectedName`, `name`), or both. Each expected value must match the project. The requested slot lists may add existing slots, drop slots, or reorder them; each slot appears at most once, and the command stages one add, remove or move per difference through identity-relative placement. A rename stages `grammar/moInflAffixTemplate/setName` and refuses blank or duplicate names on the same category.

The command stages the required operations in the Draft. It cannot create or delete a template or slot, and it does not change the FieldWorks project. A template left with no slots makes Apply refuse; delete it in the same Draft with `compose-retire-affix-template`. Without Strata, renaming an affix template marks no words in a Trial; slot changes still need a Dry Run and a bounded Trial on relevant words. Nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.
