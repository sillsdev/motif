# Installing Motif

Download the Windows x64 **Setup.exe** asset from the [Motif Releases page](https://github.com/sillsdev/motif/releases). Choose the beta version named in your invitation. Beta downloads are marked as prereleases. Run Setup and follow the installer. It installs Motif for your Windows user and creates a Start menu shortcut.

Launch **Motif** from that shortcut, then choose **Select new…** and browse to your FieldWorks `.fwdata` file. Motif reads your project. It changes nothing in it until you choose **Apply**. Motif is a tech demo, so keep a FieldWorks backup and try it on a copy of your project first.

The official Windows release includes the matching PanGloss parser. You do not need to download PanGloss separately.

Motif keeps workflow records in a file beside the FieldWorks project. For `Koro.fwdata`, the file is `Koro.motif.db`. It stores selections, pending changes and measurement metadata. It is not a saved copy of the FieldWorks project.

Motif does not support moving an existing project workspace. The database is bound to the `.fwdata` path and refers to files stored separately, so keep the project at its original path. The `.motif.db` alone is not a complete backup. A full backup includes the `.fwdata`, the `.motif.db` and the Motif worker root. The worker root holds file-backed Baselines and parser artifacts. On Windows it defaults to `%LOCALAPPDATA%\SIL\Motif`. Set `MOTIF_WORKER_ROOT` to use another location. To back up the Motif files, see [Back up the store, and what happens with an older store](guide:back-up-and-upgrade-the-store).

Motif stops the PanGloss parser if it uses more memory than a limit. This keeps one runaway word from taking the rest of your computer's memory from other programs. The limit is 75% of the memory available to Motif, or the container or cgroup limit when one applies. To change it, set the `MOTIF_PARSER_MEMORY_LIMIT` environment variable. Use a number of bytes, a number with a binary suffix such as `12GiB`, or `none`. `none` removes the limit. That is your choice to make, and while it is set one parser run can slow or crash everything else on the machine. Motif refuses any other value with a message naming the setting. A run stopped for passing the limit says so in its result. Measure with fewer parser threads or a per-word parser work limit, or raise the limit.

Beta Windows builds may be unsigned. An unsigned Setup can show **Windows protected your PC** and **Unknown publisher**. Confirm that the version and download came from the Motif GitHub Releases page and match your invitation. If you trust that source, Windows may offer **More info** and then **Run anyway**. Your organization's policy may prevent continuing. A signed build can also show a SmartScreen warning while it is new. If you cannot verify the download or Windows blocks it, ask the person running the trial for help. See [Microsoft's explanation of SmartScreen reputation](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation).

The same release offers preview downloads for Linux x64 and macOS with Apple silicon. On Linux, make the AppImage executable and run it. On macOS, extract the portable ZIP and open the Motif app. These previews are not notarized macOS distributions, and Motif does not promise support for every Linux distribution. If your system blocks the preview, report the message to the person running the trial. An Intel Mac preview is not included.

Save in FieldWorks before **Refresh**. Motif reads the last saved project, and it can do that while FieldWorks stays open. Close FieldWorks before **Apply**. Motif refuses Apply if FieldWorks still owns the project.

Motif upgrades an older project store when you open the project, if this build can read its format. It carries your authored work and drops computed results. Before it upgrades, Motif takes a verified backup in a `.motif-backups` folder beside the project, and it names the backup and the derived results it dropped. If the backup fails, nothing changes. Motif also keeps the original beside the store as a `.schemaN.bak` file. `motif store restore` brings the backup back. Motif refuses a store made by a newer Motif. Install the newer Motif, or restore a backup made before the upgrade. For damaged project or machine stores, follow [the recovery instructions](guide:when-something-goes-wrong). Remove only the Motif file the instructions identify, and leave the FieldWorks project alone. See [Back up the store, and what happens with an older store](guide:back-up-and-upgrade-the-store).

Motif keeps a local call log of command and tool names, argument names, sizes and a hash. It does not record the values you supply. The log is kept for 30 days, and `MOTIF_CALL_LOG=off` turns it off. See [The call log](guide:call-log). Motif has no usage-upload feature.

Motif reads writing systems from the project's own files and the shared writing-system repository. It makes no online language-tag lookups unless you set `MOTIF_SLDR_ONLINE=1`, so a machine without a network can open and check projects. Motif may still read a language-tag cache already on the machine from the SIL Locale Data Repository.

**Report a problem** lets you review a report before you send it. By default the report leaves out project and language data. Optional local details and AI Handoff files can contain private data, so review them before you share them.

Automatic updates are not enabled. Download and install a newer release yourself. Uninstalling Motif removes its installation and command registration. It leaves your FieldWorks project and Motif data in place.
