# Set a stem's class

Change the inflection class of an existing stem analysis. The expected value is the stored class, or `null` when the analysis has none.

```sh
motif compose-edit-stem-inflection-class --project language.fwdata --draft numerals \
  --intent '{"target":"<stem-analysis-id>","expectedInflectionClass":null,"inflectionClass":"<class-id>"}'
```

All three class fields are required. `expectedInflectionClass` and `inflectionClass` are each either a canonical id or `null`. The optional `clearFeatures` boolean (default `false`) deletes the stem analysis's `MsFeatures` alongside the class edit when present. The target must be a stem analysis with a part of speech. The desired class must belong to that part of speech or one of its ancestors. Setting `inflectionClass` to `null` clears the class. When the expected and desired values are the same and no features are cleared, the command adds no operations.

When a move leaves closed `MsFeatures` that none of the new class's restricted affixes (or those of its ancestor classes) accept, the composer emits a `compose.stem-class-feature-conflict` advisory naming the stem, new class, and conflicting feature values, and the Dry Run emits a matching warning. Set `"clearFeatures": true` to clear `MsFeatures` with the move, or remove individual features with `compose-remove-feature-value`.

Use this editor through the CLI; it is not exposed as an MCP tool.

Use a class id returned by an earlier composition in the same Draft directly in `inflectionClass`. The Draft composer declares the dependency from that reference. This edit creates no class.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects and run a Trial on affected words before Finalize; nothing touches the live project until Apply.
