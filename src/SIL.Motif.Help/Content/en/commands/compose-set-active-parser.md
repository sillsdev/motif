# Set the active parser

```sh
motif compose-set-active-parser --project language.fwdata --draft <name> \
  --intent '{"expectedActiveParser":"XAmple","activeParser":"HC"}'
```

FieldWorks parses with one engine per project: `XAmple` or `HC` (HermitCrab). The choice is stored as `ActiveParser` in the project's parser settings; a project that never set it runs XAmple. This composer sets it. `expectedActiveParser` is optional: leave it out to skip the check, or give it to refuse staging when the project no longer holds it. Apply refuses either way if the target changed after the Dry Run.

What it changes: the engine FieldWorks itself runs when the author parses, including Try A Word and the parser's stored analyses. A project built for XAmple has no HermitCrab rules and a project built for HermitCrab has no XAmple settings, so switch only when the grammar was written for the engine you choose.

What it does not change: Motif's own parsing. Trials, Screens and queries always parse with PanGloss's HermitCrab engine, whichever engine is active, so a Trial before and after this change gives the same words. This setting is not a reason to expect different Trial results.

Only the one setting changes. Every other parser setting in the project is kept. Setting the value the project already holds changes nothing.

## Repair a project that runs XAmple

`check`, `trial` and `project initialize` warn when the active parser is not `HC`. To switch:

```sh
motif new --project language.fwdata --draft use-hc --label "Use HermitCrab"
motif compose-set-active-parser --project language.fwdata --draft use-hc --intent '{"activeParser":"HC"}' --guide <section-id>
motif proposal rationale <proposalId> --project language.fwdata --text "FieldWorks should parse with HermitCrab, the parser Motif measures with."
motif proposal black use-hc --project language.fwdata --not-applicable guide --reason "Only selects the HermitCrab parser"
motif finalize --project language.fwdata --draft use-hc
motif dry-run --project language.fwdata <proposalId> --wait
motif apply --proposal <proposalId> --project language.fwdata --message "Use HermitCrab"
motif baseline capture --project language.fwdata
```

`motif new` prints the `<proposalId>`. Give the Draft a label, which Finalize needs, with `--label` on `motif new` or with `motif label`. An agent needs `--guide` and `--message` (`motif guide list --project language.fwdata` shows the section ids); a person may leave both out. With a Baseline, `check` and `trial` stop warning at the next Baseline capture. A Proposal that only sets the parser to `HC` needs no Trial, because a Trial parses with HermitCrab whatever this setting says, so it also works on a project whose Sources have no path. Setting `XAmple`, or adding any other change, still needs a Trial.

Changing the parser changes the Baseline's digest, hence the last command. Dry Runs and Trials taken against the old Baseline no longer match and must be run again.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft and inspect its Dry Run. Review the change; nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.
