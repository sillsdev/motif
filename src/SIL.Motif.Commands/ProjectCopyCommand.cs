using SIL.Motif.Host;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Projection;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Scripture;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Makes a scratch copy of a project that works at once: its saved <c>.fwdata</c>, its <c>WritingSystemStore</c>,
/// its <c>SharedSettings</c> and its <c>.motif.toml</c>, then a Baseline captured from the copy.
/// </summary>
/// <remarks>
/// <para>
/// Unless a store is asked for, the copy gets a fresh Motif store of its own, created when the Baseline is
/// captured, so it is a different project to Motif (own path, own workspace key, own tag) and never collides with the
/// source. Nothing from the source's store is carried: no Proposal, Draft, Trial, Job, lease or Baseline row. A Baseline row is keyed by
/// the project's path (<see cref="SIL.Motif.Worker.Projects.ProjectWorkspaceKey"/>), so a carried one would need re-keying across its tables; capturing from the copy's own
/// bytes costs seconds and cannot disagree with them. A caller that needs a Proposal on the copy composes it
/// there again.
/// </para>
/// <para>
/// With <see cref="ProjectCopyRequest.WithStore"/> the source store is copied as <c>store backup</c> copies it, at the
/// schema it is at, and <see cref="MotifDatabase.DetachCopiedStore"/> makes the copy its own. No Baseline is captured,
/// because opening the store would upgrade it, and the project file is placed last.
/// </para>
/// <para>
/// The source is read by <see cref="SavedProjectFileCopier"/>, with delete sharing, so a project FieldWorks holds can
/// be copied. The project lock, the <c>.bak</c>, the store and its files are never copied. Nothing is overwritten:
/// the destination file, its store or a populated <c>WritingSystemStore</c> beside it refuses the copy first, pinned by `ADestinationThatExistsIsRefusedAndNothingIsWritten`.
/// The copy's tag is chosen before anything is written (<see cref="ProjectTags.DefaultFree"/>), recorded before the
/// capture, and forgotten with the files on any later failure, so a copy is made whole or not at all.
/// The capture runs in the foreground and queues nothing, so no job commits after the command returns.
/// </para>
/// </remarks>
public static class ProjectCopyCommand
{
    private const string StagingPrefix = ".motif-copy-";

    /// <summary>Copies the project and captures the copy's Baseline under the real managed root.</summary>
    public static CommandOutcome<ProjectCopiedResponse> Copy(ProjectCopyRequest request, Actor actor) => Copy(request, actor, null);

    /// <summary>Copies the project and captures the copy's Baseline under an explicit managed root.</summary>
    public static CommandOutcome<ProjectCopiedResponse> Copy(ProjectCopyRequest request, Actor actor, string? managedRoot) =>
        Copy(request, actor, managedRoot, File.Delete);

    // The file remover is a seam, so a test can make one rollback delete fail.
    internal static CommandOutcome<ProjectCopiedResponse> Copy(ProjectCopyRequest request, Actor actor, string? managedRoot, Action<string> deleteFile)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.To))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "A destination .fwdata path is required (--to).");
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<ProjectCopiedResponse>.Refused(located.Refusal!);
        var source = located.Value!.FullFwDataPath;

        string destination;
        try { destination = MachineScope.FullPath(request.To); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "The destination path is invalid.",
                ("to", request.To), ("exceptionDetail", exception.Message));
        }
        if (!destination.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument,
                "The destination must be a .fwdata path, such as /scratch/tam/tam.fwdata.", ("to", destination));
        var destinationFolder = Path.GetDirectoryName(destination)!;
        if (OutFileGuard.CheckDirectory(destinationFolder, actor, motifOnly: true, argument: "--to") is { } confined)
            return CommandOutcome<ProjectCopiedResponse>.Refused(confined);
        var sourceFolder = Path.GetDirectoryName(source)!;
        var comparison = HostPaths.Comparison;
        if (string.Equals(destination, source, comparison) ||
            string.Equals(Path.TrimEndingDirectorySeparator(destinationFolder),
                Path.TrimEndingDirectorySeparator(sourceFolder), comparison))
            return Refused(RefusalCodes.ProjectCopySameProject, FailureReason.InvalidArgument,
                "The copy must go in a folder of its own, not into the source project's folder; nothing was written.",
                ("projectPath", source), ("to", destination));

        var stem = Path.GetFileNameWithoutExtension(destination);
        var storePath = Path.Combine(destinationFolder, stem + ".motif.db");
        var writingSystems = Path.Combine(destinationFolder, "WritingSystemStore");
        var settings = Path.Combine(destinationFolder, "SharedSettings");
        var config = Path.ChangeExtension(destination, ".motif.toml");
        var corpora = Path.Combine(destinationFolder, "corpora");
        var inTheWay = File.Exists(destination) ? destination
            : StoreNames(storePath).FirstOrDefault(File.Exists) is { } strayStore ? strayStore
            : File.Exists(config) ? config
            : Directory.Exists(writingSystems) && Directory.EnumerateFileSystemEntries(writingSystems).Any() ? writingSystems
            : Directory.Exists(settings) && Directory.EnumerateFileSystemEntries(settings).Any() ? settings
            : Directory.Exists(corpora) && Directory.EnumerateFileSystemEntries(corpora).Any() ? corpora
            : null;
        var root = managedRoot ?? SIL.Motif.Worker.RunnerOptions.ResolveRoot();
        var copyLocator = new SIL.Motif.Contract.Projects.ProjectLocator(destination, stem);
        if (inTheWay is not null)
            return Refused(RefusalCodes.ProjectCopyDestinationExists, FailureReason.Refused,
                $"'{inTheWay}' already exists. Motif never overwrites a project; name a new folder with --to. Nothing was written." +
                LeftoverHint(root, copyLocator, destination, out var suggestedTag),
                ("to", destination), ("inTheWay", inTheWay), ("projectPath", suggestedTag is null ? null : destination),
                ("suggestedTag", suggestedTag));

        string? sourceStore = null;
        if (request.WithStore)
        {
            sourceStore = ProjectDatabaseCatalog.DatabasePathFor(located.Value!);
            if (RefuseSourceStore(located.Value!, sourceStore, destinationFolder) is { } storeRefusal) return storeRefusal;
        }

        // The tag is chosen before any copying.
        string? tag = null;
        try
        {
            var taken = TakenTags(root);
            tag = ProjectTags.DefaultFree(source, destination, taken.Contains);
        }
        catch (ProjectTagException exception) when (exception.Problem == ProjectTagProblem.Unavailable)
        {
            // An unreadable source is reported by the copier; the copy's own language is read later.
        }
        catch (ProjectTagException exception)
        {
            return Refused(RefusalCodes.ProjectCopyNotRegistered, FailureReason.Refused,
                "Motif could not choose a project tag for the copy, so nothing was written. " + exception.Message,
                ("projectPath", source), ("to", destination));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                          NotSupportedException or Microsoft.Data.Sqlite.SqliteException)
        {
            return Refused(RefusalCodes.ProjectCopyNotRegistered, FailureReason.Refused,
                "Motif could not read its machine store to choose a project tag, so nothing was written: " + exception.Message,
                ("projectPath", source), ("to", destination));
        }

        var manifests = DeclaredManifests(source, destination, config, out var manifestRefusal);
        if (manifestRefusal is not null) return manifestRefusal;

        var staging = Path.Combine(destinationFolder, StagingPrefix + Guid.NewGuid().ToString("N"));
        var written = new List<string>();
        var rollback = new Rollback(storePath, root, copyLocator, deleteFile);
        IReadOnlyList<string> leftovers = [];
        // The staging folder goes first, so the folders this run made are empty when they are removed.
        using var staged = new StagingFolder(staging);
        void Undo()
        {
            staged.Dispose();
            leftovers = rollback.Run();
        }
        CommandOutcome<ProjectCopiedResponse> Fail(CommandOutcome<ProjectCopiedResponse> refusal) => WithRollbackNote(refusal, leftovers);
        try
        {
            rollback.NoteNewFolders(destinationFolder);
            Directory.CreateDirectory(destinationFolder);
            var copy = new SavedProjectFileCopier().CopyAsync(source, staging, CancellationToken.None).GetAwaiter().GetResult();
            // With a store, the project file is placed last, so a copy stopped half way is no project.
            void PlaceProject()
            {
                File.Move(copy.FwDataPath, destination);
                rollback.Files.Add(destination);
                written.Add(Path.GetFileName(destination));
            }
            if (!request.WithStore) PlaceProject();
            foreach (var folder in new[] { "WritingSystemStore", "SharedSettings" })
            {
                var from = Path.Combine(staging, folder);
                if (!Directory.Exists(from)) continue;
                var target = Path.Combine(destinationFolder, folder);
                rollback.NoteNewFolders(target);
                Directory.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(from))
                {
                    var moved = Path.Combine(target, Path.GetFileName(file));
                    File.Move(file, moved, overwrite: false);
                    rollback.Files.Add(moved);
                    written.Add(folder + "/" + Path.GetFileName(file));
                }
            }
            var sourceConfig = Path.ChangeExtension(source, ".motif.toml");
            if (File.Exists(sourceConfig))
            {
                File.Copy(sourceConfig, config, overwrite: false);
                rollback.Files.Add(config);
                written.Add(stem + ".motif.toml");
            }
            foreach (var (from, to, name) in manifests)
            {
                var folder = Path.GetDirectoryName(to)!;
                rollback.NoteNewFolders(folder);
                Directory.CreateDirectory(folder);
                File.Copy(from, to, overwrite: false);
                rollback.Files.Add(to);
                written.Add(name);
            }
            if (sourceStore is not null)
            {
                var stagedStore = Path.Combine(staging, stem + ".motif.db");
                MotifDatabase.BackUpExisting(sourceStore, stagedStore);
                // Folders named by a job id are claimed for the source before the copy can act on the same id.
                var sourceKey = ProjectWorkspaceKey.Compute(located.Value!);
                foreach (var jobId in MotifDatabase.DetachCopiedStore(stagedStore, copyLocator, ProjectWorkspaceKey.Compute))
                {
                    TrialScratchPath.Claim(TrialScratchPath.ForJob(jobId), sourceKey);
                    PanGlossInvocationStore.Claim(jobId, sourceKey);
                }
                var contentFolder = MotifDataPaths.JobInputs(storePath);
                rollback.NoteNewFolders(contentFolder);
                ProposalContentStore.CopyForCompletedTrials(sourceStore, stagedStore, storePath, rollback.Files.Add);
                if (Directory.Exists(contentFolder)) written.Add(Path.GetFileName(contentFolder));
                rollback.NoteCorpora(corpora);
                if (CopyCorpora(source, destination, corpora, written, () => SavedSources(located.Value!)) is { } refused)
                {
                    Undo();
                    return Fail(refused);
                }
                rollback.StoreStarted = true;
                File.Move(stagedStore, storePath);
                written.Add(Path.GetFileName(storePath));
                // A read takes its lease on this file and will not create it.
                File.WriteAllBytes(storePath + ".use.lock", []);
                MotifSqliteStore.StepHook.Value?.Invoke("project-copy-store-placed");
                PlaceProject();
            }
            tag = RegisterTag(root, copyLocator, tag, destination);
            rollback.Tag = tag;
            rollback.Registered = true;
        }
        catch (ProjectTagException failure)
        {
            Undo();
            return Fail(Refused(RefusalCodes.ProjectCopyNotRegistered, FailureReason.Refused,
                "The copy was stopped because its project tag could not be recorded. " + failure.Message,
                ("projectPath", source), ("to", destination), ("tag", tag)));
        }
        catch (ProjectWritingSystemsUnavailableException failure)
        {
            Undo();
            return Fail(CommandOutcome<ProjectCopiedResponse>.Refused(ProjectStoreCommand.WritingSystemRefusal(failure, source)));
        }
        catch (SavedProjectChangedException exception)
        {
            Undo();
            return Fail(Refused("baseline.source-incomplete", FailureReason.InvalidArgument, exception.Message, ("projectPath", source)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or MotifStoreLockException or Microsoft.Data.Sqlite.SqliteException)
        {
            Undo();
            return Fail(Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused,
                "Motif could not copy the project's files.",
                ("projectPath", source), ("to", destination), ("exceptionDetail", exception.Message)));
        }
        catch
        {
            Undo();
            throw;
        }
        staged.Dispose();

        if (sourceStore is not null)
        {
            var bytes = rollback.Files.Append(storePath).Concat(Directory.Exists(corpora)
                    ? Directory.EnumerateFiles(corpora, "*", SearchOption.AllDirectories) : [])
                .Sum(file => new FileInfo(file).Length);
            return CommandOutcome<ProjectCopiedResponse>.Success(
                new ProjectCopiedResponse(source, destination, null, written, tag!) { CopiedBytes = bytes });
        }

        rollback.StoreStarted = true;
        var capture = new BaselineCaptureRequest(destination, NoBackground: true);
        var captured = managedRoot is null
            ? BaselineCaptureCommand.Capture(capture)
            : BaselineCaptureCommand.Capture(capture, managedRoot);
        if (!captured.Succeeded)
        {
            Undo();
            return Fail(CommandOutcome<ProjectCopiedResponse>.Refused(captured.Refusal!));
        }
        if (captured.Value!.RegistrationFailure is { } registration)
        {
            Undo();
            return Fail(Refused(RefusalCodes.ProjectCopyNotRegistered, FailureReason.Refused,
                "The copy was stopped because its registration failed: " + registration.Message,
                ("projectPath", source), ("to", destination)));
        }
        rollback.NoteCorpora(corpora);
        var corporaDone = false;
        CommandOutcome<ProjectCopiedResponse>? corporaRefusal;
        try
        {
            corporaRefusal = CopyCorpora(source, destination, corpora, written,
                () => SourceQuery.Read<IReadOnlyList<SourceListEntry>>(destination, null,
                    (context, _, _) => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(context.Entries)));
            corporaDone = corporaRefusal is null;
        }
        finally
        {
            if (!corporaDone)
            {
                Undo();
            }
        }
        if (corporaRefusal is not null) return Fail(corporaRefusal);
        return CommandOutcome<ProjectCopiedResponse>.Success(
            new ProjectCopiedResponse(source, destination, captured.Value.Token, written, tag!));
    }

    // Each file the source's settings name, checked at the source and mapped beside the copy's settings.
    private static List<(string From, string To, string Name)> DeclaredManifests(
        string source, string destination, string destinationConfig, out CommandOutcome<ProjectCopiedResponse>? refusal)
    {
        refusal = null;
        var found = new List<(string, string, string)>();
        var sourceConfig = Path.ChangeExtension(source, ".motif.toml");
        if (!File.Exists(sourceConfig)) return found;
        IReadOnlyList<ReviewWordSetConfiguration> sets;
        try { sets = ProjectConfigurationFile.Parse(File.ReadAllText(sourceConfig), sourceConfig).ReviewWordSets; }
        catch (Exception exception) when (exception is ProjectConfigurationException or IOException or UnauthorizedAccessException)
        {
            refusal = Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused,
                "The project's settings could not be read, so the files they name cannot be copied: " + exception.Message,
                ("projectPath", source), ("to", destination));
            return found;
        }
        var sourceFolder = MachineScope.FullPath(Path.GetDirectoryName(sourceConfig)!);
        var destinationFolder = MachineScope.FullPath(Path.GetDirectoryName(destinationConfig)!);
        foreach (var set in sets.Where(set => set.Manifest is not null))
        {
            if (Path.IsPathRooted(set.Manifest)) continue;
            string from;
            try { from = set.ResolveManifestPath(sourceConfig)!; }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                refusal = Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused,
                    $"Review word set '{set.Id}' names a manifest path that is not valid: " + exception.Message,
                    ("projectPath", source), ("to", destination));
                return found;
            }
            var relative = Path.GetRelativePath(sourceFolder, from);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                refusal = Refused(RefusalCodes.ProjectCopyCorporaUnsupported, FailureReason.InvalidArgument,
                    $"Review word set '{set.Id}' names manifest {from}, outside the project folder, which a copy does not carry. Move it beside the project or give its absolute path.",
                    ("projectPath", source), ("to", destination), ("path", from));
                return found;
            }
            if (!File.Exists(from))
            {
                refusal = Refused(RefusalCodes.ProjectCopySourceMissing, FailureReason.InvalidArgument,
                    $"Review word set '{set.Id}' names manifest {from}, which does not exist, so the copy's settings would name a file it lacks. " +
                    "Restore the file or remove the set, then copy again.",
                    ("projectPath", source), ("to", destination), ("path", from));
                return found;
            }
            // The corpora copy carries a manifest under corpora, and a second copy of it would fail.
            if (relative.StartsWith("corpora" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            if (found.All(item => item.Item1 != from))
                found.Add((from, Path.Combine(destinationFolder, relative), relative.Replace(Path.DirectorySeparatorChar, (char)47)));
        }
        return found;
    }

    // The tags of the Known projects whose files still exist; a moved or deleted project's tag is free.
    private static HashSet<string> TakenTags(string managedRoot) =>
        KnownProjectRegistry.ListExisting(managedRoot)
            .Where(known => known.ProjectTag is not null && File.Exists(known.FullFwDataPath))
            .Select(known => known.ProjectTag!)
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> StoreNames(string storePath) =>
        new[] { "", "-wal", "-shm", "-journal", ".owner.lock", ".use.lock", ".rebuilding", ".upgrading" }.Select(suffix => storePath + suffix);

    // Records the tag, choosing again when another copy took it first.
    private static string RegisterTag(string root, SIL.Motif.Contract.Projects.ProjectLocator copy, string? chosen, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            var tag = chosen ?? ProjectTags.DefaultFree(destination, destination, TakenTags(root).Contains);
            try { KnownProjectRecorder.SetTag(root, copy, tag); return tag; }
            catch (ProjectTagException exception) when (exception.Problem == ProjectTagProblem.Taken && attempt < 8)
            {
                chosen = ProjectTags.DefaultFree(destination, destination, TakenTags(root).Contains);
                if (chosen == tag) chosen = null;
            }
        }
    }

    // A copy left by an older build was made but never registered: its files and store are there with no tag.
    private static string LeftoverHint(string managedRoot, SIL.Motif.Contract.Projects.ProjectLocator copy, string destination, out string? suggestedTag)
    {
        suggestedTag = null;
        try
        {
            var folder = Path.GetDirectoryName(destination)!;
            if (!File.Exists(destination) && Directory.Exists(folder) &&
                Directory.EnumerateDirectories(folder, StagingPrefix + "*").Any())
            {
                // Only what a copy writes is named; anything else in the folder is not Motif's to speak for.
                var stem = Path.GetFileNameWithoutExtension(destination);
                var left = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName)
                    .Where(name => name!.StartsWith(StagingPrefix, StringComparison.Ordinal) ||
                        name.StartsWith(stem + ".motif.", StringComparison.Ordinal) ||
                        name is "WritingSystemStore" or "SharedSettings" or "corpora")
                    .Order(StringComparer.Ordinal);
                return $" A stopped copy left {string.Join(", ", left)} in '{folder}', and no project file. " +
                       "Next: check that no copy is still running, remove what it left, and copy again.";
            }
            if (!File.Exists(destination) || KnownProjectRecorder.ReadTag(managedRoot, copy) is not null) return "";
            suggestedTag = ProjectTags.DefaultFree(destination, destination, TakenTags(managedRoot).Contains);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                          Microsoft.Data.Sqlite.SqliteException or ProjectTagException) { return ""; }
        return $" This looks like a copy an older build left unregistered (it has no project tag). Next: keep it with " +
               $"`motif project tag --set {suggestedTag} --project \"{destination}\"`, or delete its folder and copy again.";
    }

    // Says what the rollback left behind; a refusal that follows a rollback never claims more than was removed.
    private static CommandOutcome<ProjectCopiedResponse> WithRollbackNote(
        CommandOutcome<ProjectCopiedResponse> outcome, IReadOnlyList<string> leftovers)
    {
        var refusal = outcome.Refusal!;
        if (leftovers.Count == 0)
            return CommandOutcome<ProjectCopiedResponse>.Refused(new Refusal(refusal.Code, refusal.Reason,
                refusal.Message + " Everything the copy had written was removed.", refusal.Facts.ToDictionary(pair => pair.Key, pair => pair.Value)));
        var facts = refusal.Facts.ToDictionary(pair => pair.Key, pair => pair.Value);
        facts["leftover"] = string.Join("; ", leftovers);
        return CommandOutcome<ProjectCopiedResponse>.Refused(new Refusal(refusal.Code, refusal.Reason,
            refusal.Message + " Motif could not remove everything the copy had written. Left behind: " + string.Join("; ", leftovers) + ".", facts));
    }

    // Copies the corpora folder, after checking each Source has its file.
    private static CommandOutcome<ProjectCopiedResponse>? CopyCorpora(string source, string destination, string corpora, List<string> written,
        Func<CommandOutcome<IReadOnlyList<SourceListEntry>>> readSources)
    {
        var facts = new[] { ("projectPath", (string?)source), ("to", destination) };
        var located = ProjectStoreCommand.LocateProject(source);
        if (!located.Succeeded)
            return Refused(RefusalCodes.ProjectCopySourcesUnreadable, FailureReason.Refused,
                $"The copy's Sources could not be checked because the source project could not be located: {located.Refusal!.Message}", facts);
        var entries = readSources();
        if (!entries.Succeeded)
            return Refused(RefusalCodes.ProjectCopySourcesUnreadable, FailureReason.Refused,
                $"The copy's Sources could not be read ({entries.Refusal!.Code}: {entries.Refusal.Message}), so the copy cannot be checked for missing files.", facts);
        var sourceCorpora = MachineScope.FullPath(Path.Combine(Path.GetDirectoryName(source)!, "corpora"));
        foreach (var entry in entries.Value!.Where(entry => entry.Status == SourceStatus.Active && entry.Kind != SourceKind.Paratext))
        {
            if (entry.Error is not null)
                return Refused(RefusalCodes.ProjectCopySourcesUnreadable, FailureReason.Refused,
                    $"Source '{entry.Id}' has an error ({entry.Error}), so the copy cannot be checked for its file.", facts);
            if (entry.Path.Length == 0 || Path.IsPathRooted(entry.Path)) continue;
            var file = Path.GetFullPath(entry.Path, sourceCorpora);
            var relative = Path.GetRelativePath(sourceCorpora, file);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
                return Refused(RefusalCodes.ProjectCopyCorporaUnsupported, FailureReason.InvalidArgument,
                    $"Source '{entry.Id}' names {file}, outside the corpora folder, which a copy does not carry. Move the file into corpora or give its absolute path.",
                    ("projectPath", source), ("to", destination), ("sourceId", entry.Id), ("path", file));
            if (!File.Exists(file) && !Directory.Exists(file))
                return Refused(RefusalCodes.ProjectCopySourceMissing, FailureReason.InvalidArgument,
                    $"Source '{entry.Id}' names {file}, which does not exist, so the copy would hold a Source with no words. " +
                    "Restore the file or remove the Source, then copy again.",
                    ("projectPath", source), ("to", destination), ("sourceId", entry.Id), ("path", file));
        }
        if (!Directory.Exists(sourceCorpora)) return null;
        if (CorpusFolderCopy.FirstLink(sourceCorpora) is { } link)
            return Refused(RefusalCodes.ProjectCopyCorporaUnsupported, FailureReason.InvalidArgument,
                $"The corpora folder holds a symbolic link, {link}, which a copy does not carry. Replace it with the file itself.",
                ("projectPath", source), ("to", destination), ("path", link));
        try
        {
            CorpusFolderCopy.Copy(sourceCorpora, corpora);
            written.Add("corpora");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused,
                "Motif could not copy the project's corpora folder.",
                ("projectPath", source), ("to", destination), ("exceptionDetail", exception.Message));
        }
    }

    // A source store that cannot be copied, or would not fit on the disk.
    private static CommandOutcome<ProjectCopiedResponse>? RefuseSourceStore(
        SIL.Motif.Contract.Projects.ProjectLocator source, string storePath, string destinationFolder)
    {
        var exists = false;
        var stopped = ProjectStoreCommand.RunOperation<object>(source.FullFwDataPath, () =>
        {
            exists = MotifDatabase.Exists(storePath, source);
            return CommandOutcome<object>.Success(new object());
        });
        if (!stopped.Succeeded) return CommandOutcome<ProjectCopiedResponse>.Refused(stopped.Refusal!);
        if (!exists)
            return Refused(RefusalCodes.StoreBackupNoStore, FailureReason.NotFound,
                $"There is no Motif store, '{Path.GetFileName(storePath)}', beside this project to copy. Copy without --with-store.",
                ("projectPath", source.FullFwDataPath), (RefusalFactNames.StorePath, storePath));
        try
        {
            var schema = MotifDatabase.ReadStoreFileFacts(storePath).SchemaVersion;
            if (schema > MotifSchema.CurrentSchema)
                return CommandOutcome<ProjectCopiedResponse>.Refused(ProjectStoreCommand.VersionRefusal(
                    new MotifStoreVersionException(storePath, "A newer Motif wrote this store; install it to copy the store.")
                    { Newer = true }, source.FullFwDataPath));
            MotifDatabase.RefuseOtherProjectOrNewerWorker(storePath, source, MotifProductVersion.Current);
            // The store counts twice: editing the copy journals the pages it changes.
            var folder = Path.GetDirectoryName(source.FullFwDataPath)!;
            var bytes = new[] { storePath, storePath, storePath + "-wal", source.FullFwDataPath }
                .Concat(new[] { "corpora", "WritingSystemStore", "SharedSettings" }.Select(name => Path.Combine(folder, name))
                    .Where(Directory.Exists).SelectMany(path => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)))
                .Where(File.Exists).Sum(file => new FileInfo(file).Length);
            if (!MotifSqliteStore.HasRoom(destinationFolder, bytes, out var neededMb, out var freeMb))
                return Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused,
                    $"The copy needs about {neededMb} MiB and the disk has {freeMb} MiB free. Nothing was written.",
                    ("projectPath", source.FullFwDataPath), ("to", destinationFolder));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException)
        {
            return CommandOutcome<ProjectCopiedResponse>.Refused(
                ProjectStoreCommand.StoreRefusal(exception, "project.operation-io", source.FullFwDataPath));
        }
    }

    // The copy of a store has no Baseline yet, so its Sources are read from the saved source project.
    private static CommandOutcome<IReadOnlyList<SourceListEntry>> SavedSources(SIL.Motif.Contract.Projects.ProjectLocator source)
    {
        try
        {
            return ProjectReadCache.ReadSaved(source, (_, cache) =>
                CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(SourceList.Read(cache)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or SavedProjectChangedException)
        {
            return CommandOutcome<IReadOnlyList<SourceListEntry>>.Refused(new Refusal(RefusalCodes.ProjectCopySourcesUnreadable,
                FailureReason.Refused, exception.Message, new Dictionary<string, string>()));
        }
    }

    private sealed class StagingFolder(string path) : IDisposable
    {
        public void Dispose()
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    // Undoes one copy. It deletes only the paths this run recorded, and names whatever it cannot delete.
    private sealed class Rollback(string storePath, string managedRoot,
        SIL.Motif.Contract.Projects.ProjectLocator locator, Action<string> deleteFile)
    {
        private readonly List<string> _newFolders = [];

        public List<string> Files { get; } = [];
        public bool StoreStarted { get; set; }
        public bool Registered { get; set; }
        public string? Tag { get; set; }
        public string? CorporaFolder { get; private set; }
        public bool CorporaExisted { get; private set; }

        public void NoteCorpora(string folder)
        {
            CorporaFolder = folder;
            CorporaExisted = Directory.Exists(folder);
        }

        // Records the folders a later CreateDirectory will make: the path and its missing parents.
        public void NoteNewFolders(string folder)
        {
            var missing = new List<string>();
            for (var at = MachineScope.FullPath(folder); !string.IsNullOrEmpty(at) && !Directory.Exists(at); at = Path.GetDirectoryName(at)!)
                missing.Add(at);
            _newFolders.AddRange(missing.AsEnumerable().Reverse());
        }

        public IReadOnlyList<string> Run()
        {
            var left = new List<string>();
            void Try(string path, Action<string> remove)
            {
                try { remove(path); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { left.Add(path); }
            }
            foreach (var file in Enumerable.Reverse(Files)) if (File.Exists(file)) Try(file, deleteFile);
            if (StoreStarted)
                foreach (var store in StoreNames(storePath)) if (File.Exists(store)) Try(store, deleteFile);
            if (CorporaFolder is { } corpora && Directory.Exists(corpora))
            {
                if (!CorporaExisted) Try(corpora, path => Directory.Delete(path, recursive: true));
                else
                {
                    foreach (var directory in Directory.EnumerateDirectories(corpora)) Try(directory, path => Directory.Delete(path, recursive: true));
                    foreach (var file in Directory.EnumerateFiles(corpora)) Try(file, deleteFile);
                }
            }
            foreach (var folder in Enumerable.Reverse(_newFolders))
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Try(folder, path => Directory.Delete(path));
            if (Registered)
            {
                try { KnownProjectRecorder.Forget(managedRoot, locator); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                                  NotSupportedException or Microsoft.Data.Sqlite.SqliteException)
                { left.Add("project tag '" + Tag + "' is still registered for " + locator.FullFwDataPath); }
            }
            return left;
        }
    }

    private static CommandOutcome<ProjectCopiedResponse> Refused(
        string code, FailureReason reason, string message, params (string Key, string? Value)[] facts) =>
        CommandOutcome<ProjectCopiedResponse>.Refused(new Refusal(code, reason, message,
            facts.Where(fact => fact.Value is not null).ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal)));
}
