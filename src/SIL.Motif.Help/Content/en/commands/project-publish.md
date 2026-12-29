# Copy a project for publication

`project publish` writes a copy of a project without its issues, for publishing the project file. The working project is only read.

```text
motif project publish --project <fwdata> --to <new-fwdata> [--keep-label <label>] [--json]
```

Every issue is left out unless `--keep-label` names a label. An issue that carries it is kept with its number, title, status and description, and nothing else: no comment, question, closing note, word list, session, author, label, link, Proposal or parent. A field added to issues later stays out too. Every kept issue stands at the top level. Other Notebook records and the rest of the project stay. A hyperlink to a left-out issue is removed and its text stays.

The result counts the issues left out and kept, names the kept issues whose parent was left out, and lists the kept titles and descriptions that name a left-out issue (`BI-7`). Those words are not changed: read them before publishing. Each list holds at most 100 items.

`--to` is a `.fwdata` path in a folder that is missing or empty, outside the working project's folder (an agent may name one only inside the worker root or the `motif-out` folder of the system temp folder); otherwise it refuses with `project.copy-destination-exists` or `project.copy-same-project`. The folder gets the project file, its `WritingSystemStore/*.ldml` files and `SharedSettings/LexiconSettings.plsx`. A user's own settings file, the Motif store, `.motif.toml`, corpora, backups and linked files are not copied.

The result lists the file, web and FieldWorks links in the kept issues; read them before publishing. When FieldWorks has the project open it says so, since the copy holds the last saved state.

Before the copy gets its name, it is checked from its XML as `project publish-check` does, and for home folder paths, this machine's name and, in file names and settings files, the user name. A failure deletes the copy. The name of a person written in the project is not searched for.

`project.publish-unsafe` means nothing was published because the copy could hold an issue's text or lose a person's: issue fields that are incompatible or ambiguous; an issue with records below it or itself below a record; a record with issue fields and no number; a kept closed issue with no paragraph beginning `Closure (`; a kept issue that links to a left-out one; a removed record still named other than by a hyperlink; or a finished copy that failed the check. A record typed `Motif issue` without issue fields is left out and counted.

The copy is made in a private folder under the temp folder (`SIL.Motif.Scratch`, with the user id on Linux and macOS), which holds the issues until they are removed. It is deleted when the command ends. If the process is killed, it stays until a later Motif command that borrows a temp folder deletes it, and the destination may hold a `.partial` file and settings files that were not checked.

The command is not an MCP tool.
