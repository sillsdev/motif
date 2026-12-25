# Set rules on clitics

```sh
motif compose-set-not-on-clitics --project language.fwdata --draft <name> \
  --intent '{"expectedNotOnClitics":true,"notOnClitics":false}'
```

The parser runs the project's phonological rules on a word before any clitic attaches to it, unless the project's parser settings say otherwise. This composer sets that choice: `true` keeps the rules off the clitic, so a clitic keeps its own spelling; `false` runs the rules on the word with its clitic attached, so a rule can change the clitic's sounds too. A project that never set the choice holds `true`. `expectedNotOnClitics` is optional: leave it out to take the value Motif reads while preparing the Draft, or give it to refuse staging when the project no longer holds it. Apply refuses either way if the target changed after the Dry Run.

Only the one setting changes. Every other parser setting in the project is kept. Setting the value the project already holds changes nothing the parser reads.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and compare bounded before and after Trials with the same words, clitic forms included. Review the after Report; nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.
