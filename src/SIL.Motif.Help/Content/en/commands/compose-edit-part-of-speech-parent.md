# Move a part of speech

Move an existing part of speech, with its subcategories, under another part of speech, or back to the top level of the category list.

```sh
motif compose-edit-part-of-speech-parent --project language.fwdata --draft sme-d001 \
  --intent '{"partOfSpeech":"<category-id>","parent":"<new-parent-id>"}'
```

`partOfSpeech` and `parent` are required and the intent is closed. `parent` is a part of speech id, or `null` for the top level. FieldWorks moves a category by dragging it in the Categories list; this stages the same change.

The category keeps its identity, name, features, inflection classes, affix slots and templates, and its subcategories go with it. Every analysis that names it, stem, inflectional affix, unclassified affix and derivational from and to, keeps naming it, so no stem or affix is rewritten. To change which category stems have, use `compose-set-stem-part-of-speech` for one stem or `compose-set-stem-part-of-speech-by-query` for a query.

The command refuses, and changes nothing, when:

- the category or the parent does not exist, or the ids name other kinds of object;
- the parent is the category itself or one of its own subcategories (`edit-part-of-speech-parent.cycle`);
- the parent already owns the category (`edit-part-of-speech-parent.same-parent`).

The Dry Run lists the old and new owner's categories before and after, and warns with what moves with the category (counts of subcategories, inflection classes, affix slots, affix templates and the analyses that name the subtree) and what the new ancestors change. HermitCrab reads an affix template or analysis that names a category as reaching that category and all its subcategories, finds a slot by walking up the owners, and lets a category without a default inflection class take its parent's. So the affix templates and analyses of an ancestor only the old chain holds stop reaching the subtree, and those of one only the new chain holds start to. The warning gives the counts; its preview lists every ancestor and object. Run a Trial to count the words that change.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects before Finalize; nothing touches the live project until Apply.
