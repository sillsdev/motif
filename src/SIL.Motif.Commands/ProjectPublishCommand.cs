using SIL.LCModel.Infrastructure;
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
    private const int ListedLooks = 10;

    private const string NotCopied =
        "The Motif store, settings file (.motif.toml), corpora, backups and linked files are not copied.";

    /// <summary>Note emitted when <c>--private-word</c> is omitted.</summary>
    public const string PrivateWordsOmittedNote =
        "Names in notes and texts were not looked for; pass --private-word <text> to check for them.";

    /// <summary>Writes the copy for publication.</summary>
    public static CommandOutcome<ProjectPublishedResponse> Publish(ProjectPublishRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<ProjectPublishedResponse>.Refused(located.Refusal!);
        var source = located.Value!.FullFwDataPath;
        if (request.KeepLabel is { } label && (string.IsNullOrWhiteSpace(label) || label == "true"))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "--keep-label needs a label.");
        var excludeTexts = request.ExcludeTexts ?? [];
        if (excludeTexts.Any(entry => string.IsNullOrWhiteSpace(entry) || entry == "true"))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "--exclude-text needs a Text GUID or title.");
        var privateWords = request.PrivateWords ?? [];
        if (ValidatePrivateWords(privateWords) is { } badPrivateWord)
            return CommandOutcome<ProjectPublishedResponse>.Refused(badPrivateWord);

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
        if (OutFileGuard.CheckDirectory(folder, actor, motifOnly: true, argument: "--to") is { } confined)
            return CommandOutcome<ProjectPublishedResponse>.Refused(confined);
        var projectFolder = Path.TrimEndingDirectorySeparator(Resolved(Path.GetDirectoryName(source)!)) + Path.DirectorySeparatorChar;
        var resolved = Path.TrimEndingDirectorySeparator(Resolved(folder)) + Path.DirectorySeparatorChar;
        if (resolved.StartsWith(projectFolder, HostPaths.Comparison))
            return Refused(RefusalCodes.ProjectCopySameProject, FailureReason.InvalidArgument,
                "The copy must go outside the working project's folder; nothing was written.",
                ("projectPath", source), ("to", destination));
        if (File.Exists(folder) || (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()))
            return Refused(RefusalCodes.ProjectCopyDestinationExists, FailureReason.Refused,
                $"'{folder}' is not empty. A copy for publication goes into a new or empty folder, so that nothing else is published " +
                "with it. Nothing was written.", ("to", destination), ("inTheWay", folder));

        return ProjectStoreCommand.RunOperation(source, () => Write(source, destination, request.KeepLabel, excludeTexts, request.DropTexts, privateWords));
    }

    private static CommandOutcome<ProjectPublishedResponse> Write(
        string source, string destination, string? keepLabel, IReadOnlyList<string> excludeTexts, bool dropTexts,
        IReadOnlyList<string> privateWords)
    {
        var folder = Path.GetDirectoryName(destination)!;
        var made = false;
        var finished = false;
        var written = new List<string>();
        IDisposable? claim = null;
        var held = File.Exists(source + ".lock");
        // This copy holds the issues until they are removed, so it stays in private temp, not beside the project.
        using var scratch = ScratchCopies.Lend("publish");
        try
        {
            var copy = new SavedProjectFileCopier().CopyAsync(source, scratch.Path, CancellationToken.None).GetAwaiter().GetResult();
            var before = MotifPublicationCheck.Read(copy.FwDataPath);
            var loader = new FwDataProjectLoader();
            MotifIssuePublication publication;
            MotifTextStripResult texts;
            MotifCleaning cleaning;
            using (var cache = new ScratchCacheFactory(loader).OpenPrivateCopy(copy.Copy, source))
            {
                publication = MotifIssuePublisher.LeaveOut(cache, keepLabel);
                texts = MotifTextStripper.Strip(cache, excludeTexts, dropTexts);
                cleaning = MotifPublicationCleaner.Clean(cache);
                // The linked files are not copied, and the folder's path may name a person: LCModel writes its own placeholder.
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.LinkedFilesRootDir =
                    Path.Combine(cache.ProjectId.ProjectFolder, "LinkedFiles"));
                loader.Save(cache);
            }
            // Read before the links are taken out, which would hide one that a kept issue still held.
            Require(Faults(MotifPublicationCheck.LeftOutWords(before, MotifPublicationCheck.Read(copy.FwDataPath))));
            var stagedFiles = SavedProjectFileCopier.CapturedFiles(copy.FwDataPath).Skip(1).Where(IsPublished)
                .Prepend((Path.GetFileName(destination), copy.FwDataPath)).ToList();
            var saved = MotifPublicationScan.Read(stagedFiles, publication.RemovedGuids, privateWords);
            Require(saved.Refusals);
            var removedLinks = MotifIssuePublisher.RemoveLinks(copy.FwDataPath, publication.RemovedGuids);

            var absent = !Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            claim = PublishFolderClaim.TryTake(folder);
            if (claim is null)
                return Refused(RefusalCodes.ProjectCopyDestinationExists, FailureReason.Refused,
                    $"'{folder}' is in use by another publish or holds files. Nothing was written.",
                    ("to", destination), ("inTheWay", folder));
            made = absent;
            var placed = new List<(string Relative, string Path)>();
            foreach (var (relative, path) in SavedProjectFileCopier.CapturedFiles(copy.FwDataPath).Skip(1).Where(IsPublished))
            {
                var target = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Place(path, target, written);
                placed.Add((relative, target));
            }
            // The project file takes its name last, after the check, so a stopped publish leaves no project.
            var partial = destination + ".partial";
            Place(copy.FwDataPath, partial, written);
            placed.Insert(0, (Path.GetFileName(destination), partial));
            var shipped = saved.Shipped.Concat(Verify(placed, publication, before, privateWords))
                .Concat(cleaning.Unsure)
                .Distinct().GroupBy(item => item.Kind, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new PublishWarning(group.Key, group.Count(), group.Select(item => item.Place)
                    .Take(group.Key == MotifPublicationScan.LookKind ? ListedLooks : int.MaxValue).ToList())).ToList();
            var media = MotifPublicationCheck.MediaLinks(partial);
            File.Move(partial, destination);
            finished = true;

            var cleaned = cleaning.Cleaned.Concat(texts.Cleaned).ToList();
            return CommandOutcome<ProjectPublishedResponse>.Success(new ProjectPublishedResponse(
                source, destination, publication.LeftOut, publication.Kept.Count,
                publication.Kept.Take(ListLimit).ToList(), publication.ParentLeftOut.Take(ListLimit).ToList(),
                publication.Mentions.Take(ListLimit).Select(mention => new PublishedMention(mention.Issue, mention.Names)).ToList(),
                publication.Links.Take(ListLimit)
                    .Select(links => new PublishedLinks(links.Issue, links.Targets.Take(ListLimit).ToList())).ToList(),
                held, shipped, media, removedLinks, cleaned, placed.Select(file => file.Relative).ToList(), NotCopied,
                texts.StrippedTexts,
                privateWords.Count == 0 ? PrivateWordsOmittedNote : null));
        }
        catch (MotifTextExcludeNotFoundException exception)
        {
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument,
                exception.Message + " Nothing was published.", ("excludeText", exception.Entry), ("projectPath", source));
        }
        catch (MotifPublishUnsafeException exception)
        {
            return Refused(RefusalCodes.ProjectPublishUnsafe, FailureReason.Refused,
                exception.Message + " Nothing was published.",
                ("projectPath", MotifPublicationScan.RedactPathIfPrivate(source, privateWords)));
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
            claim?.Dispose();
            if (!finished && made) RemoveIfEmpty(folder);
        }
    }

    // A list of what is taken: a user's own settings file, for one, is named for the account.
    private static bool IsPublished((string Relative, string Path) file) =>
        file.Relative == "SharedSettings/LexiconSettings.plsx" ||
        file.Relative.StartsWith("WritingSystemStore/", StringComparison.Ordinal) &&
        file.Relative.EndsWith(".ldml", StringComparison.OrdinalIgnoreCase);

    // Only a file this publish created is listed for deletion.
    private static void Place(string from, string to, List<string> written)
    {
        using var input = File.OpenRead(from);
        using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
        written.Add(to);
        input.CopyTo(output);
    }

    private static IReadOnlyList<MotifShippedName> Verify(IReadOnlyList<(string Relative, string Path)> placed,
        MotifIssuePublication publication, IReadOnlyList<MotifPublishedIssue> before,
        IReadOnlyList<string> privateWords)
    {
        var issues = MotifPublicationCheck.Read(placed[0].Path);
        var scan = MotifPublicationScan.Read(placed, publication.RemovedGuids, privateWords);
        var wrong = scan.Refusals.Concat(Faults(MotifPublicationCheck.LeftOutWords(before, issues))).ToList();
        wrong.AddRange(Faults(issues.Where(issue => issue.OtherFields.Count > 0)
            .Select(issue => $"{issue.Id} still holds {string.Join(", ", issue.OtherFields)}")));
        if (issues.Count != publication.Kept.Count)
            wrong.Add(new($"the copy holds {issues.Count} issues where {publication.Kept.Count} were to be kept", null, ""));
        Require(wrong);
        return scan.Shipped;
    }

    private static IEnumerable<MotifScanRefusal> Faults(IEnumerable<string> sentences) =>
        sentences.Select(sentence => new MotifScanRefusal(sentence, null, ""));

    private static void Require(IEnumerable<MotifScanRefusal> wrong)
    {
        var lines = MotifScanRefusal.Grouped(wrong);
        if (lines.Count > 0)
            throw new MotifPublishUnsafeException("The copy failed its check: " + string.Join("; ", lines) + ".");
    }

    // The folder a path leads to when every link on the way is followed.
    private static string Resolved(string path, int depth = 0)
    {
        var full = MachineScope.FullPath(path);
        var current = Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var entry = new DirectoryInfo(current);
            if (entry.LinkTarget is not null && depth < 40 && entry.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                current = Resolved(target.FullName, depth + 1);
        }
        return current;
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
        var privateWords = request.PrivateWords ?? [];
        if (ValidatePrivateWords(privateWords) is { } badPrivateWord)
            return CommandOutcome<ProjectPublishCheckResponse>.Refused(badPrivateWord);
        var source = located.Value!.FullFwDataPath;
        return ProjectStoreCommand.RunOperation(source, () =>
        {
            IReadOnlyList<MotifPublishedIssue> issues;
            try
            {
                issues = MotifPublicationCheck.Read(source);
                if (privateWords.Count > 0)
                {
                    var filesToScan = SavedProjectFileCopier.CapturedFiles(source).Skip(1).Where(IsPublished)
                        .Prepend((Path.GetFileName(source), source)).ToList();
                    var lines = MotifScanRefusal.Grouped(MotifPublicationScan.ReadPrivateWords(filesToScan, privateWords));
                    if (lines.Count > 0)
                        return CommandOutcome<ProjectPublishCheckResponse>.Refused(new Refusal(RefusalCodes.ProjectPublishUnsafe,
                            FailureReason.Refused, string.Join("; ", lines) + ".",
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["projectPath"] = MotifPublicationScan.RedactPathIfPrivate(source, privateWords),
                            }));
                }
            }
            catch (Exception exception) when (exception is MotifPublishUnsafeException or System.Xml.XmlException)
            {
                return CommandOutcome<ProjectPublishCheckResponse>.Refused(new Refusal(RefusalCodes.ProjectPublishUnsafe,
                    FailureReason.Refused, exception.Message,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["projectPath"] = MotifPublicationScan.RedactPathIfPrivate(source, privateWords),
                    }));
            }
            return CommandOutcome<ProjectPublishCheckResponse>.Success(new ProjectPublishCheckResponse(
                source, issues.Count, issues.Count(issue => issue.OtherFields.Count > 0), issues.Count(issue => !issue.Numbered),
                issues.OrderByDescending(issue => issue.OtherFields.Count > 0).Take(CheckLimit)
                    .Select(issue => new PublishCheckIssue(issue.Id,
                        issue.Title.Length > TitleLimit ? issue.Title[..TitleLimit] + "..." : issue.Title, issue.OtherFields))
                    .ToList(),
                privateWords.Count == 0 ? PrivateWordsOmittedNote : null));
        });
    }

    private static Refusal? ValidatePrivateWords(IReadOnlyList<string> privateWords) =>
        privateWords.Any(string.IsNullOrWhiteSpace)
            ? new Refusal(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument,
                "--private-word needs a non-empty word or name.",
                new Dictionary<string, string>(StringComparer.Ordinal))
            : null;

    private static CommandOutcome<ProjectPublishedResponse> Refused(string code, FailureReason reason, string message,
        params (string Key, string? Value)[] facts) =>
        CommandOutcome<ProjectPublishedResponse>.Refused(new Refusal(code, reason, message,
            facts.Where(fact => fact.Value is not null).ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal)));
}
