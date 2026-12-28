# Copy a project for publication

`project publish` writes a copy of a project without its issues, for publishing the project file. The working project is only read.

```text
motif project publish --project <fwdata> --to <new-fwdata> [--keep-label <label>] [--json]
```

Every issue is left out unless `--keep-label` names a label. An issue that carries it is kept with its number, title, status and description, and nothing else: no comment, question, closing note, word list, session, author, label, link, Proposal or parent. A field added to issues later stays out too. Every kept issue stands at the top level. Other Notebook records and the rest of the project stay. A hyperlink to a left-out issue is removed and its text stays.

The result counts the issues left out and kept, names the kept issues whose parent was left out, and lists the kept titles and descriptions that name a left-out issue (`BI-7`). Those words are not changed: read them before publishing. Each list holds at most 100 items.

`--to` is a `.fwdata` path in a folder that is missing or empty (an agent may name one only inside the worker root or the `motif-out` folder of the system temp folder); otherwise it refuses with `project.copy-destination-exists`, and the working project's own folder refuses with `project.copy-same-project`. The folder gets the project file, its `WritingSystemStore` and its `SharedSettings`. The Motif store, `.motif.toml`, corpora, backups and linked files are not copied.

`project.publish-unsafe` means a Notebook record is shaped so that cutting it could publish an issue's text or lose a person's: an issue with records below it or itself below a record, a record with issue fields and no number, or a removed record still named other than by a hyperlink. Nothing is written.

The command is not an MCP tool.
