# Initialize a project

Prepare a FieldWorks project to hold human judgments about Parsimony recommendations. Motif creates the reserved Notebook fields and saves them in the project after you confirm: two for judgments (data and visible ID) and five for issues. It also adds the "Motif issue" Notebook record type, and a Notebook with a record-type list if the project has none.

```text
motif project initialize --project <fwdata> --confirm "Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?" [--add-semantic-domains] [--json]
```

Initialization adds each FieldWorks list the project lacks altogether and changes no list the project has. It leaves a missing or empty semantic domain list alone and says so, unless you give `--add-semantic-domains`: that adds SIL Global's list, licensed [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). A list with anything in it is never touched.

When the project's parser settings name no active parser, initialization also sets it to `HC` (HermitCrab), and the result says so. This applies to a project that is otherwise already initialized. No other parser setting changes. A project that names `XAmple` is left as it is, with a warning that gives the [repair commands](cmd:compose-set-active-parser). Parser settings that cannot be read as XML are left unchanged, with a warning to fix them in FieldWorks.

This command is available in the CLI and is never exposed as an MCP tool. The confirmation text must match exactly. Initialization does not create a judgment, an issue, a Notebook record, a Proposal, or a writing system.

The project must have an analysis writing system. If Motif finds an incompatible or duplicate definition with a reserved name, resolve it deliberately in FieldWorks and run initialization again. Motif does not rename or repair an existing definition.

A project that still has the older single field named `MotifHumanJudgment` is refused: delete Motif's test/demo judgment records and that field in FieldWorks, then initialize again. Motif does not convert old records.

Motif keeps a byte-checked recovery copy of the original project before it saves. Motif cannot undo a save, so the project is recoverable from that copy. If Motif cannot establish whether the save completed, the refusal names the recovery copy and gives the restore step: Close FieldWorks, then copy the recovery copy over the project file. Motif never restores the project by itself. A successful run that keeps a copy names it but gives no restore step, because restoring would undo the initialization. Inspect the saved project before you restore or retry.
