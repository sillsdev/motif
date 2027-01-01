# Export a FieldWorks backup

`project export` writes a `.fwbackup` of a project that FieldWorks's Restore accepts, so a fixed project can go back to its author without a hand-built zip.

```text
motif project export --project <fwdata> --out <file.fwbackup|folder> [--comment <text>] [--include-configuration] [--include-linked-files] [--include-supporting-files] [--include-spell-check] [--include-send-receive] [--force] [--json]
```

Motif does not write the zip itself. It runs LibLCM's own `ProjectBackupService`, the writer FieldWorks's Backup runs, so the layout (the project's `.fwdata`, `BackupSettings/BackupSettings.xml`, `WritingSystemStore` and `SharedSettings`), the settings file and the name are FieldWorks's. The name is `<Project> <yyyy-MM-dd HHmm> <comment>.fwbackup`. As FieldWorks does, the export leaves the settings it backed up in the project's `BackupSettings` folder.

`--out` is a file ending in `.fwbackup`, used as named, or an existing folder, which gets a file with FieldWorks's name. An existing file is replaced only with `--force`. The five `--include-*` flags are the five optional parts of FieldWorks's Backup dialog: configuration settings, linked files (pictures and media), supporting files, spell-checking additions and Send/Receive data. Each is off unless named. A file the writer cannot read is left out and listed in `skippedFiles`.

The export opens the project the way Apply does, so a project FieldWorks has open refuses with `project.in-use`; close it, or back up from FieldWorks. A backup the writer cannot finish refuses with `project.backup-failed` and leaves no file. The backup holds the saved project, not a Draft or Proposal. It does not change the project, so it is also an MCP tool (`project_export`). An MCP caller may write only inside the worker root or `motif-out` (`read.out-outside-allowed-roots`); a command-line agent (`--autonomous`) or person may write wherever the operating system permits, with `--force` replacing only an unchanged file Motif wrote for any agent.

To restore, open the `.fwbackup` in FieldWorks, or give it to any Motif command that takes a project: Motif restores it into a new folder beside the backup.
