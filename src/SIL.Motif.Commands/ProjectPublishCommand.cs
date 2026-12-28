using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands;

/// <summary>
/// Writes a copy of a project for publication, without its issues. The working project is only read: the change is made
/// and saved in a scratch copy, and only the finished project files reach the destination.
/// </summary>
public static class ProjectPublishCommand
{
    private const int ListLimit = 100;
    private const int CheckLimit = 50;
    private const int TitleLimit = 80;

    private const string NotCopied =
        "The Motif store, settings file (.motif.toml), corpora, backups and linked files are not copied.";

    /// <summary>Writes the copy, or refuses and leaves nothing at the destination.</summary>
    public static CommandOutcome<ProjectPublishedResponse> Publish(ProjectPublishRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<ProjectPublishedResponse>.Refused(located.Refusal!);
        var source = located.Value!.FullFwDataPath;
        if (request.KeepLabel is { } label && (string.IsNullOrWhiteSpace(label) || label == "true"))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "--keep-label needs a label.");

        string destination;
        try { destination = MachineScope.FullPath(request.To); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "The destination path is invalid.",
                ("to", request.To), ("exceptionDetail", exception.Message));
        }
        if (!destination.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument,
                "The destination must be a .fwdata path, such as /publish/tam/tam.fwdata.", ("to", destination));
        var folder = Path.GetDirectoryName(destination)!;
        if (OutFileGuard.CheckDirectory(folder, actor, motifOnly: true) is { } confined)
            return CommandOutcome<ProjectPublishedResponse>.Refused(confined);
        if (string.Equals(Path.TrimEndingDirectorySeparator(folder),
                Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(source)!), HostPaths.Comparison))
            return Refused(RefusalCodes.ProjectCopySameProject, FailureReason.InvalidArgument,
                "The copy must go in a folder of its own, not into the working project's folder; nothing was written.",
                ("projectPath", source), ("to", destination));
        if (File.Exists(folder) || (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()))
            return Refused(RefusalCodes.ProjectCopyDestinationExists, FailureReason.Refused,
                $"'{folder}' is not empty. A copy for publication goes into a new or empty folder, so that nothing else is published " +
                "with it. Nothing was written.", ("to", destination), ("inTheWay", folder));

        return ProjectStoreCommand.RunOperation(source, () => Write(source, destination, request.KeepLabel));
    }

    private static CommandOutcome<ProjectPublishedResponse> Write(string source, string destination, string? keepLabel)
    {
        var folder = Path.GetDirectoryName(destination)!;
        var made = false;
        var finished = false;
        var written = new List<string>();
        using var scratch = ScratchCopies.Lend("publish", source);
        try
        {
            var copy = new SavedProjectFileCopier().CopyAsync(source, scratch.Path, CancellationToken.None).GetAwaiter().GetResult();
            var loader = new FwDataProjectLoader();
            MotifIssuePublication publication;
            using (var cache = new ScratchCacheFactory(loader).OpenPrivateCopy(copy.Copy, source))
            {
                publication = MotifIssuePublisher.LeaveOut(cache, keepLabel);
                loader.Save(cache);
            }
            var links = MotifIssuePublisher.RemoveLinks(copy.FwDataPath, publication.RemovedGuids);

            made = !Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            var copied = new List<string>();
            foreach (var (relative, path) in SavedProjectFileCopier.CapturedFiles(copy.FwDataPath).Skip(1))
            {
                var target = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                written.Add(target);
                File.Copy(path, target, overwrite: false);
                copied.Add(relative);
            }
            // The project file is placed last and whole, so a copy stopped half way is no project.
            var partial = destination + ".partial";
            written.Add(partial);
            File.Copy(copy.FwDataPath, partial, overwrite: false);
            File.Move(partial, destination);
            copied.Insert(0, Path.GetFileName(destination));
            finished = true;

            return CommandOutcome<ProjectPublishedResponse>.Success(new ProjectPublishedResponse(
                source, destination, publication.LeftOut, publication.Kept.Count,
                publication.Kept.Take(ListLimit).ToList(), publication.ParentLeftOut.Take(ListLimit).ToList(),
                publication.Mentions.Take(ListLimit).Select(mention => new PublishedMention(mention.Issue, mention.Names)).ToList(),
                links, copied, NotCopied));
        }
        catch (MotifPublishUnsafeException exception)
        {
            return Refused(RefusalCodes.ProjectPublishUnsafe, FailureReason.Refused,
                exception.Message + " Nothing was published.", ("projectPath", source));
        }
        catch (ProjectWritingSystemsUnavailableException failure)
        {
            return CommandOutcome<ProjectPublishedResponse>.Refused(ProjectStoreCommand.WritingSystemRefusal(failure.ForProject(source), source));
        }
        catch (SavedProjectChangedException exception)
        {
            return Refused("baseline.source-incomplete", FailureReason.InvalidArgument, exception.Message, ("projectPath", source));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Refused(RefusalCodes.ProjectCopyFailed, FailureReason.Refused, "Motif could not write the copy.",
                ("projectPath", source), ("to", destination), ("exceptionDetail", exception.Message));
        }
        finally
        {
            if (!finished && written.Count > 0)
            {
                foreach (var file in written) File.Delete(file);
                foreach (var side in new[] { "WritingSystemStore", "SharedSettings" })
                    RemoveIfEmpty(Path.Combine(folder, side));
            }
            if (!finished && made) RemoveIfEmpty(folder);
        }
    }

    private static void RemoveIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    /// <summary>Reads a project file and reports which issues it holds, without changing it.</summary>
    public static CommandOutcome<ProjectPublishCheckResponse> Check(ProjectPublishCheckRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<ProjectPublishCheckResponse>.Refused(located.Refusal!);
        var source = located.Value!.FullFwDataPath;
        return ProjectStoreCommand.RunOperation(source, () =>
        {
            using var read = new SavedProjectRead(located.Value!);
            var found = read.Read((_, cache) => MotifIssuePublisher.Inspect(cache));
            var other = found.Issues.Count(issue => issue.OtherFields.Count > 0);
            return CommandOutcome<ProjectPublishCheckResponse>.Success(new ProjectPublishCheckResponse(
                source, found.Issues.Count, other, found.Unnumbered.Count,
                found.Issues.OrderByDescending(issue => issue.OtherFields.Count > 0).Take(CheckLimit)
                    .Select(issue => new PublishCheckIssue(issue.Id,
                        issue.Title.Length > TitleLimit ? issue.Title[..TitleLimit] + "..." : issue.Title, issue.OtherFields))
                    .ToList()));
        });
    }

    private static CommandOutcome<ProjectPublishedResponse> Refused(string code, FailureReason reason, string message,
        params (string Key, string? Value)[] facts) =>
        CommandOutcome<ProjectPublishedResponse>.Refused(new Refusal(code, reason, message,
            facts.Where(fact => fact.Value is not null).ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal)));
}
