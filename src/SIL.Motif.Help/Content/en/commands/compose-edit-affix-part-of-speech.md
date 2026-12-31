# Set an affix's part of speech

Set the part of speech of one affix analysis: an inflectional affix's category, a derivational affix's From or To category, or an unclassified affix's category. The expected value is the stored category, or `null` when the analysis has none.

```sh
motif compose-edit-affix-part-of-speech --project language.fwdata --draft retarget \
  --intent '{"target":"<affix-analysis-id>","expectedPartOfSpeech":"<current-part-of-speech-id>","partOfSpeech":"<new-part-of-speech-id>"}'
```

`target`, `expectedPartOfSpeech` and `partOfSpeech` are required and the intent is closed. With `side` `to`, `partOfSpeech` may be `null`: the affix then makes no category of its own, the parser keeps the category of the word it attaches to, and FieldWorks shows the To category as unknown. Use it for an affix that keeps the class of its base. Emptying it deletes the analysis's To inflection class, and setting a To category again does not bring the class back; To inflection features and exception features stay. The Dry Run names the class it deletes and what stays. FieldWorks' detail view does not keep From and To apart here: emptying To there empties From too, and choosing a From while To is empty fills To with the same category. No other category can be left empty. A derivational analysis has two categories, so it also needs `side`: `from` for the category it attaches to, `to` for the category it makes; any other kind of affix analysis leaves `side` out. A stem analysis is refused with the command to use: `compose-set-stem-part-of-speech`, or `compose-edit-compound-rule` for a compound rule's member. When the expected and desired values are the same, the command adds no operations.

The command does not refuse for what the change does to the analysis. Changing the category can leave behind a slot, inflection feature or class that belonged to the old category, and LibLCM may drop some of them. The Dry Run carries one warning for the analysis, with a structured preview, that lists:

- the category before and after;
- the senses of the entry that use the analysis, each with its id and gloss;
- the inflection class, features and slots the change dropped;
- the ones the analysis still holds although the new category and its ancestors do not carry them.

The warning is read from the scratch project the Draft ran on, so it shows what the change did. Run a Trial on words that use the affix before a person Applies the Proposal.

Run many at once with `compose-batch`. Use this editor through the CLI, or over MCP as a step of `motif_compose_batch`; it has no tool of its own. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation.

## When not to use this

- The entry also has a real second use in the other category: add a second analysis with `compose-add-morphosyntax-analysis` and point the sense at it with `compose-set-sense-msa`.
- The affix is really of another kind (inflectional, derivational): change its kind with `compose-change-affix-kind`.
