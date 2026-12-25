# Set the active parser

```sh
motif compose-set-active-parser --project language.fwdata --draft <name> \
  --intent '{"expectedActiveParser":"XAmple","activeParser":"HC"}'
```

FieldWorks parses with one engine per project: `XAmple` or `HC` (HermitCrab). The choice is stored as `ActiveParser` in the project's parser settings; a project that never set it runs XAmple. This composer sets it. `expectedActiveParser` is optional: leave it out to skip the check, or give it to refuse staging when the project no longer holds it. Apply refuses either way if the target changed after the Dry Run.

What it changes: the engine FieldWorks itself runs when the author parses, including Try A Word and the parser's stored analyses. A project built for XAmple has no HermitCrab rules and a project built for HermitCrab has no XAmple settings, so switch only when the grammar was written for the engine you choose.

What it does not change: Motif's own parsing. Trials, Screens and queries always parse with PanGloss's HermitCrab engine, whichever engine is active, so a Trial before and after this change gives the same words. This setting is not a reason to expect different Trial results.

Only the one setting changes. Every other parser setting in the project is kept. Setting the value the project already holds changes nothing.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft and inspect its Dry Run. Review the change; nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.
