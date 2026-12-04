using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Makes a scratch copy of a project that works at once: its saved <c>.fwdata</c>, its <c>WritingSystemStore</c>,
/// its <c>SharedSettings</c> and its <c>.motif.toml</c>, then a Baseline captured from the copy.
/// </summary>
/// <remarks>
/// <para>
/// The copy gets a fresh Motif store of its own, created when the Baseline is captured, so it is a different
/// project to Motif (own path, own workspace key, own tag) and never collides with the source. Nothing from the
/// source's store is carried: no Proposal, Draft, Trial, Job, lease or Baseline row. A Baseline row is keyed by
/// the project's path (<see cref="SIL.Motif.Worker.Projects.ProjectWorkspaceKey"/>), so a carried one would need re-keying across its tables; capturing from the copy's own
/// bytes costs seconds and cannot disagree with them. A caller that needs a Proposal on the copy composes it
/// there again.
/// </para>
/// <para>
/// The source is read by <see cref="SavedProjectFileCopier"/>, with delete sharing, so a project FieldWorks holds can
/// be copied. The project lock, the <c>.bak</c>, the store and its files are never copied. Nothing is overwritten:
/// the destination file, its store or a populated <c>WritingSystemStore</c> beside it refuses the copy first, pinned by `ADestinationThatExistsIsRefusedAndNothingIsWritten`.
/// The capture runs in the foreground and queues nothing, so no job commits after the command returns.
/// </para>
/// </remarks>
public static class ProjectCopyCommand
{
    /// <summary>Copies the project and captures the copy's Baseline under the real managed root.</summary>
    public static CommandOutcome<ProjectCopiedResponse> Copy(ProjectCopyRequest request) => Copy(request, null);

    /// <summary>Copies the project and captures the copy's Baseline under an explicit managed root.</summary>
    public static CommandOutcome<ProjectCopiedResponse> Copy(ProjectCopyRequest request, string? managedRoot)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.To))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "A destination .fwdata path is required (--to).");
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<ProjectCopiedResponse>.Refused(located.Refusal!);
        var source = located.Value!.FullFwDataPath;

        string destination;
        try { destination = Path.GetFullPath(request.To); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "The destination path is invalid.",
                ("to", request.To), ("exceptionDetail", exception.Message));
        }
        if (!destination.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument,
                "The destination must be a .fwdata path, such as /scratch/tam/tam.fwdata.", ("to", destination));
        var destinationFolder = Path.GetDirectoryName(destination)!;
        var sourceFolder = Path.GetDirectoryName(source)!;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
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
        var inTheWay = File.Exists(destination) ? destination
            : File.Exists(storePath) ? storePath
            : File.Exists(config) ? config
            : Directory.Exists(writingSystems) && Directory.EnumerateFileSystemEntries(writingSystems).Any() ? writingSystems
            : Directory.Exists(settings) && Directory.EnumerateFileSystemEntries(settings).Any() ? settings
            : null;
        if (inTheWay is not null)
            return Refused(RefusalCodes.ProjectCopyDestinationExists, FailureReason.Refused,
                $"'{inTheWay}' already exists. Motif never overwrites a project; name a new folder with --to. Nothing was written.",
                ("to", destination), ("inTheWay", inTheWay));

        var staging = Path.Combine(destinationFolder, ".motif-copy-" + Guid.NewGuid().ToString("N"));
        var written = new List<string>();
        try
        {
            Directory.CreateDirectory(destinationFolder);
            var copy = new SavedProjectFileCopier().CopyAsync(source, staging, CancellationToken.None).GetAwaiter().GetResult();
            File.Move(copy.FwDataPath, destination);
            written.Add(Path.GetFileName(destination));
            foreach (var folder in new[] { "WritingSystemStore", "SharedSettings" })
            {
                var staged = Path.Combine(staging, folder);
                if (!Directory.Exists(staged)) continue;
                var target = Path.Combine(destinationFolder, folder);
                Directory.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(staged))
                {
                    File.Move(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                    written.Add(folder + "/" + Path.GetFileName(file));
                }
            }
            var sourceConfig = Path.ChangeExtension(source, ".motif.toml");
            if (File.Exists(sourceConfig))
            {
                File.Copy(sourceConfig, config, overwrite: false);
                written.Add(stem + ".motif.toml");
            }
        }
        catch (ProjectWritingSystemsUnavailableException failure)
        {
            Cleanup(destination, destinationFolder, written);
            return CommandOutcome<ProjectCopiedResponse>.Refused(ProjectStoreCommand.WritingSystemRefusal(failure, source));
        }
        catch (InvalidDataException exception)
        {
            Cleanup(destination, destinationFolder, written);
            return Refused("baseline.source-incomplete", FailureReason.InvalidArgument, exception.Message, ("projectPath", source));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Cleanup(destination, destinationFolder, written);
            return Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused,
                "Motif could not copy the project's files, and removed what it had written.",
                ("projectPath", source), ("to", destination), ("exceptionDetail", exception.Message));
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        var capture = new BaselineCaptureRequest(destination, NoBackground: true);
        var captured = managedRoot is null
            ? BaselineCaptureCommand.Capture(capture)
            : BaselineCaptureCommand.Capture(capture, managedRoot);
        if (!captured.Succeeded)
        {
            Cleanup(destination, destinationFolder, written, stem);
            return CommandOutcome<ProjectCopiedResponse>.Refused(captured.Refusal!);
        }
        var copyLocator = new SIL.Motif.Contract.Projects.ProjectLocator(destination, stem);
        var tag = captured.Value!.RegistrationFailure is null
            ? KnownProjectRecorder.ReadTag(managedRoot ?? SIL.Motif.Worker.RunnerOptions.ResolveRoot(), copyLocator)
            : null;
        if (tag is null)
            return Refused(RefusalCodes.ProjectCopyNotRegistered, FailureReason.Refused,
                "The copy was made and has a Baseline, but it has no project tag on this machine" +
                (captured.Value.RegistrationFailure is { } registration ? ": " + registration.Message : ", because the language code and the folder name are both taken or unusable") +
                ". Set one with 'project tag --set <tag> --project <copy>'.",
                ("projectPath", destination), ("baselineBundleDigest", captured.Value.Token.BundleDigest));
        return CommandOutcome<ProjectCopiedResponse>.Success(
            new ProjectCopiedResponse(source, destination, captured.Value.Token, written));
    }

    // Removes the files this command wrote and its capture store, and the folder when it is then empty.
    private static void Cleanup(string destination, string folder, IReadOnlyList<string> written, string? storeStem = null)
    {
        try
        {
            if (storeStem is not null && Directory.Exists(folder))
                foreach (var store in Directory.EnumerateFiles(folder, storeStem + ".motif.db*")) File.Delete(store);
            foreach (var name in written)
            {
                var path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) File.Delete(path);
            }
            if (File.Exists(destination)) File.Delete(destination);
            foreach (var sub in new[] { "WritingSystemStore", "SharedSettings" })
            {
                var path = Path.Combine(folder, sub);
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
            }
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static CommandOutcome<ProjectCopiedResponse> Refused(
        string code, FailureReason reason, string message, params (string Key, string? Value)[] facts) =>
        CommandOutcome<ProjectCopiedResponse>.Refused(new Refusal(code, reason, message,
            facts.Where(fact => fact.Value is not null).ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal)));
}
