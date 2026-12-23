# When something goes wrong

If a command is refused, first read the message. It names a refusal code and often what to do next, such as saving in FieldWorks, capturing a new Baseline, or removing a change that no longer fits.

Report problems through [GitHub Issues](https://github.com/sillsdev/motif/issues). If you cannot use GitHub, email the report to [john_lambert@sil.org](mailto:john_lambert@sil.org). Include `motif --version`, your operating system, the command and the refusal code. Error text, paths and parser traces can contain project or language data; review them before you share them.

If Motif says the project store was made by a newer version, install the newer Motif, or restore a backup you made with `motif store restore`. Motif upgrades an older store when you open the project, keeps what you and agents wrote, and keeps the old store in a `pre-upgrade` folder that `motif store restore` takes. Your FieldWorks project is not touched. See [Back up the store, and what happens with an older store](guide:back-up-and-upgrade-the-store).

If Motif says its file for this project is damaged, stop every Motif process ([`worker stop`](cmd:worker%20stop) stops the job runner). Keep a copy of the matching `.motif.db` file beside the project's `.fwdata` file if support may need it. Remove only that Motif file, then run the command again; changes not applied yet will be lost, but the FieldWorks project is unchanged. If you cannot confirm the file belongs to Motif, leave it in place and ask for help.

If Motif cannot read its machine store, stop every Motif process and keep a copy of the `motif.db` file at the path shown in the recovery instructions. Move or remove that file only if you can confirm it is Motif's machine store, then run Motif again. Its Known projects and local usage history will be cleared; FieldWorks projects and their pending changes are unchanged. If you cannot confirm the file belongs to Motif, leave it in place and ask for help.
