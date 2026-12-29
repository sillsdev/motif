# Copy a project for publication

`project publish` writes a copy of a project without its issues, for publishing the project file. The working project is only read.

```text
motif project publish --project <fwdata> --to <new-fwdata> [--keep-label <label>] [--json]
```

## What is cut from the copy

Only the copy is changed.

- A path into a home folder, and any other absolute path (a drive, a network share, `file:`, `/mnt` and the like), is cut to its file name in a Source's `MotifSourcePath` and in the Notes of Text segments. Windows paths and backslashes doubled by JSON are read too. A path in quotes may hold spaces and ends at the closing quote. Every other character, writing system and style stays.
- Every Apply record loses its message, and its user unless that is a marker such as `external-host`. The time, mode and digest stay, so `motif log` still reads the record and shows `user=''  message=""`.

A path that cannot be cut safely stays: one with no closing quote, an unquoted one that may run on past a space, or one that ends at a home folder's own name. A home folder path that stays refuses the copy. The result counts what was cut by kind (`source-path`, `note-path`, `apply-message`, `apply-user`) with the first ten places.

## Issues

Every issue is left out unless `--keep-label` names a label. An issue that carries it is kept with its number, title, status and description, and nothing else: no comment, question, closing note, word list, session, author, label, link, Proposal or parent. A field added to issues later stays out too. Every kept issue stands at the top level. Other Notebook records and the rest of the project stay. A hyperlink to a left-out issue is removed and its text stays.

The result counts the issues left out and kept, names the kept issues whose parent was left out, and lists the kept titles and descriptions that name a left-out issue (`BI-7`). Those words are not changed: read them before publishing. Each list holds at most 100 items.

`--to` is a `.fwdata` path in a folder that is missing or empty, outside the working project's folder (an agent may name one only inside the worker root or the `motif-out` folder of the system temp folder); otherwise it refuses with `project.copy-destination-exists` or `project.copy-same-project`. The folder gets the project file, its `WritingSystemStore/*.ldml` files and `SharedSettings/LexiconSettings.plsx`. A user's own settings file, the Motif store, `.motif.toml`, corpora, backups and linked files are not copied.

Linked files are not copied. The copy's linked files folder is set to its own `LinkedFiles` folder, and the result counts the media links that will not resolve. The working project keeps its setting.

The result lists the file, web and FieldWorks links in the kept issues; read them before publishing. When FieldWorks has the project open it says so, since the copy holds the last saved state.

Before the copy gets its name it is checked from its XML as `project publish-check` does, against the issues the project held. A home folder path anywhere (yours in any spelling, after any prefix), or this machine's name as a word, even an ordinary one, refuses; so does the user name in a file name or a settings file.

The result also lists what ships and may name a person or a machine, to read before publishing: people, media and picture paths, other absolute paths, Motif's judgement records with their actor names, the user name in the project's words, and links of a person's to left-out issues, whose words stay. The text output gives each kind's count and first three places; `--json` gives all.

`project.publish-unsafe` means nothing was published because the copy could hold an issue's text or lose a person's: issue fields that are incompatible or ambiguous; an issue with records below it or itself below a record; a record with issue fields and no number; a kept closed issue with no paragraph beginning `Closure (`; a kept issue that links to a left-out one or quotes its title exactly (titles of 12 characters or more); a removed record still named other than by a hyperlink; or a finished copy that failed the check. The message groups the faults by field, with a count and the first ten records. A record typed `Motif issue` without issue fields is left out and counted.

A former issue whose Motif fields and type were both cleared cannot be told from any other Notebook record, so it ships; the definitions of the Motif fields and the gaps in issue numbers also show that issues existed.

The copy is made in a private folder under the temp folder (`SIL.Motif.Scratch`, with the user id on Linux and macOS), which holds the issues until they are removed. It is deleted when the command ends. If the process is killed, it stays until a later Motif command that borrows a temp folder deletes it, and the destination may hold `.motif-publish.lock`, a `.partial` file and settings files that were not checked; delete that folder before publishing into it again.

The command is not an MCP tool.
