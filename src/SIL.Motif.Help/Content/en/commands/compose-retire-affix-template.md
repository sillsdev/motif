# Retire an affix template

Delete an inflectional affix template.

```sh
motif compose-retire-affix-template --project language.fwdata --draft template-merge \
  --intent '{"template":"<template-id>"}'
```

`template` is required and the intent is closed. The command deletes one template of a part of speech and works in the same Draft as earlier `compose-edit-affix-template` edits, or in `compose-batch`. Its slots and the affixes in them stay.

A template that still lists slots is deleted too, as FieldWorks does when a person deletes one. Words that parsed only through it then stop parsing, so move any slot you want to keep into another template with `compose-edit-affix-template` first, and run a Trial.

The command refuses, changing nothing, while anything other than the part of speech that owns the template refers to it, such as a stored word analysis.

A template with no slots makes Apply refuse (`apply.dropped-grammar`, `grammar.template.no-slots`), so retire the template you emptied in the same Draft. To keep a template and only turn it off, FieldWorks has a Disabled box; Motif has no composer for it.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation. Nothing touches the live project until Apply.
