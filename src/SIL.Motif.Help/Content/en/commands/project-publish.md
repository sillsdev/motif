# Copy a project for publication

`project publish` writes a copy of a project without its issues, for publishing the project file. The working project is only read.

```text
motif project publish --project <fwdata> --to <new-fwdata> [--keep-label <label>] [--exclude-text <guid|title>] [--drop-texts] [--private-word <text>] [--json]
```

## What is cut from the copy

Only the copy is changed. `publish` cuts the paths it recognises and lists what it is unsure of; it cannot find every path or name, so **a person should look at the copy before publishing it**.

- A path into a home folder, and another absolute path (a drive, a network share, `file:`, `/mnt` and the like), is cut to its file name in a Source's `MotifSourcePath` and in the Notes of Text segments. Windows paths and backslashes doubled by JSON are read too. A path in quotes may hold spaces and ends at the closing quote. Every other character, writing system and style stays.
- So that prose such as `the /data/ form` or `V:/VV` stays, a path outside a home folder is cut only if its last part has a file extension or it has at least two folders above that part. Under a home folder, a last part without an extension is kept only if at least two folders stand between it and `home` or `Users`, since it may be the account's name.
- Every Apply record loses its message, and its user unless that is a marker such as `external-host`. The time, mode and digest stay, so `motif log` still reads the record and shows `user=''  message=""`.
- An Apply record that does not parse is left out of the copy whole.
- The Notebook record that `apply --note` writes loses its `Message:` paragraph. It is known by its `Motif change` type together with its `Receipt:` line, with the message right after. A record with only one of the two, or with the message moved, is not changed and is listed as `apply-note-unsure` among the things to read before publishing.

A path that cannot be cut safely stays: one with no closing quote, an unquoted one with another slash later on its line, one that the rules above do not allow to be cut, or one in a text that takes too long to read. With only one folder between `home` and the last part, that part is kept only if it has a common file extension. A home folder path that `publish` recognises and cannot cut refuses the copy. The result counts what was cut by kind (`source-path`, `note-path`, `apply-record-unreadable`, `apply-note`, `apply-message`, `apply-user`) with the first ten places.

`look-before-publishing` lists, with a count and the first ten places, each text where a slash still follows a cut path's name, where `home`, `Users` or `Documents and Settings` still stands between separators with a name after it, or that took too long to read. It refuses nothing.

## Texts

Motif-written decision Texts (those in the Genre "Motif", or that lost that Genre) are always stripped from the copy, along with their owned objects, charts, hyperlinks, and wordforms that appear only in them. Ordinary corpus Texts (including Texts in the Genre "Motif Corpus") stay unless excluded.

- `--exclude-text <guid|title>` (repeatable) strips additional Texts matching the given GUID or title (case-insensitive, Unicode-normalized across writing systems) from the copy only, with no human-only guard. If a value matches no Text, nothing is published and the command refuses with `project.invalid`.
- `--drop-texts` strips every Text from the copy.

The result reports the total in `strippedTexts` and lists the removed records in `cleaned` under `motif-text` and `excluded-text` (first ten each).

## Issues

Every issue is left out unless `--keep-label` names a label. An issue that carries it is kept with its number, title, status and description, and nothing else: no comment, question, closing note, word list, session, author, label, link, Proposal or parent. A field added to issues later stays out too. Every kept issue stands at the top level. Other Notebook records and the rest of the project stay. A hyperlink to a left-out issue is removed and its text stays.

The result counts the issues left out and kept, names the kept issues whose parent was left out, and lists the kept titles and descriptions that name a left-out issue (`BI-7`). Those words are not changed: read them before publishing. Each list holds at most 100 items.

`--to` is a `.fwdata` path in a folder that is missing or empty, outside the working project's folder (an MCP caller may name one only inside the worker root or the `motif-out` folder of the system temp folder; a command-line agent with `--autonomous` or a person may write wherever the operating system permits); otherwise it refuses with `project.copy-destination-exists` or `project.copy-same-project`. The folder gets the project file, its `WritingSystemStore/*.ldml` files and `SharedSettings/LexiconSettings.plsx`. A user's own settings file, the Motif store, `.motif.toml`, corpora, backups and linked files are not copied.

Linked files are not copied. The copy's linked files folder is set to its own `LinkedFiles` folder, and the result counts the media links that will not resolve. The working project keeps its setting.

The result lists the file, web and FieldWorks links in the kept issues; read them before publishing. When FieldWorks has the project open it says so, since the copy holds the last saved state.

Before the copy gets its name it is checked from its XML as `project publish-check` does, against the issues the project held. A home folder path anywhere (yours in any spelling, after any prefix), or this machine's name as a word, even an ordinary one, refuses; so does the user name in a file name or a settings file.

- `--private-word <text>` (repeatable) checks the copy everywhere (texts, `.fwdata` records, notes, Guide paragraphs, `SharedSettings/LexiconSettings.plsx`, `WritingSystemStore/*.ldml`, and file names) case-insensitively and inside longer words. While any match remains, publishing is refused with `project.publish-unsafe`, the count of matching places, and the first ten places. Motif changes none of them and never stores or echoes the private words. Empty or whitespace-only values are refused with `project.invalid`. When `--private-word` is omitted, the result includes a one-line note saying that names in notes and texts were not looked for.

The result also lists what ships and may name a person or a machine, to read before publishing: people, media and picture paths, other absolute paths, Motif's judgement records with their actor names, the user name in the project's words, and links of a person's to left-out issues, whose words stay. The text output gives each kind's count and first three places (ten for `look-before-publishing`); `--json` gives all, and ten for that kind.

`project.publish-unsafe` means nothing was published because the copy could hold an issue's text or lose a person's: issue fields that are incompatible or ambiguous; an issue with records below it or itself below a record; a record with issue fields and no number; a kept closed issue with no paragraph beginning `Closure (`; a kept issue that links to a left-out one or quotes its title exactly (titles of 12 characters or more); a removed record still named other than by a hyperlink; or a finished copy that failed the check. The message groups the faults by field, with a count and the first ten records. A record typed `Motif issue` without issue fields is left out and counted.

A former issue whose Motif fields and type were both cleared cannot be told from any other Notebook record, so it ships; the definitions of the Motif fields and the gaps in issue numbers also show that issues existed.

The copy is made in a private folder under the temp folder (`SIL.Motif.Scratch`, with the user id on Linux and macOS), which holds the issues until they are removed. It is deleted when the command ends. If the process is killed, it stays until a later Motif command that borrows a temp folder deletes it, and the destination may hold `.motif-publish.lock`, a `.partial` file and settings files that were not checked; delete that folder before publishing into it again.

The command is not an MCP tool.
