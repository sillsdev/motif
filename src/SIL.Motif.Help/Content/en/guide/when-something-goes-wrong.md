# When something goes wrong

If a command or action is refused, first read the message in Motif. It often explains what needs to change, such as saving in FieldWorks, refreshing the Baseline, or removing a change that no longer fits.

You can open the same report preview from [Settings](guide:settings). It is also available from a refusal or a stalled parse.

For a problem report, choose **Report a Problem** in Settings (or **Report a problem** in the status bar) and review the preview. By default it includes Motif and PanGloss versions, your operating system, the window action, the refusal code, the command's exit status when available, and a stack without file locations. It leaves out project paths and names, words, grammar, and raw parser output. You can choose **Include Local Details** to add the error text and facts, which include everything shown under Details and sometimes more, such as the places Motif looked for a missing PanGloss; those may contain project or language data. Copying the report or opening the issue form happens only after you review the preview, and the issue form is not submitted automatically.

Send feedback through [GitHub Issues](https://github.com/sillsdev/motif/issues). If you cannot use GitHub, copy the reviewed report and email it to [john_lambert@sil.org](mailto:john_lambert@sil.org). Review any local details before you share them.

If Motif says the project store was made by a newer version, install the newer Motif. Or restore a backup you made with `motif store restore`. Motif does not offer to delete a newer store. Motif upgrades an older store when you open the project keeps what you and agents wrote, and keeps the old store in a `pre-upgrade` folder that `motif store restore` takes. Your FieldWorks project is not touched. See [Back up the store, and what happens with an older store](guide:back-up-and-upgrade-the-store).

If Motif says its file for this project is damaged, close every Motif window. Keep a copy of the matching `.motif.db` file beside the project's `.fwdata` file if support may need it. Remove only that Motif file, then reopen the project; changes not applied yet will be lost, but the FieldWorks project is unchanged. If you cannot confirm the file belongs to Motif, leave it in place and ask for help.

If Motif cannot read its machine store, close every Motif window and keep a copy of the `motif.db` file at the path shown in the recovery instructions. Move or remove that file only if you can confirm it is Motif's machine store, then reopen Motif. Its Known projects and local usage history will be cleared; FieldWorks projects and their pending changes are unchanged. If you cannot confirm the file belongs to Motif, leave it in place and ask for help.

The parser trace in **Why This Analysis?** is visible when **View → Diagnostics** is on. You can save or copy diagnostic information for a particular word. It can include real word forms and morphological details, so review it before sharing.

If the app stops after an error, the separate **Motif Has Stopped** window keeps the full error under **Details** and offers **Report a Problem**. The same preview shows what will be copied or placed in the issue form. The local **Details** may contain project paths or linguistic information; they are added to a report only when you choose **Include Local Details**.

![Recorded Diagnostics evidence](shot:try-word-typing/trace)
