using SIL.LCModel;
using SIL.LCModel.DomainServices.BackupRestore;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Commands;

/// <summary>
/// Exports a project as a <c>.fwbackup</c> that FieldWorks's Restore accepts, written by LibLCM's own backup writer, so the zip
/// layout, <c>BackupSettings.xml</c> and file name are FieldWorks's. The file goes through <see cref="OutFileGuard"/>, so an agent
/// may write only inside the allowed roots; the verb is not an MCP tool.
/// </summary>
public static class ProjectExportCommand
{
    /// <summary>Writes the backup, or refuses and writes none, pinned by `ANameThatIsNotAFwbackupIsRefusedAndNothingIsWritten`.</summary>
    public static CommandOutcome<ProjectExportedResponse> ExportBackup(ProjectExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Out) || request.Out is "true")
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "A .fwbackup path or an existing folder is required (--out).");
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<ProjectExportedResponse>.Refused(located.Refusal!);
        var source = located.Value!.FullFwDataPath;

        string target;
        try { target = Path.GetFullPath(request.Out); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument, "The --out path is invalid.",
                ("out", request.Out), ("exceptionDetail", exception.Message));
        }
        var intoFolder = Directory.Exists(target);
        if (!intoFolder && !target.EndsWith(FieldWorksBackup.Extension, StringComparison.OrdinalIgnoreCase))
            return Refused(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument,
                "--out must be a .fwbackup path, such as /backups/Koro.fwbackup, or an existing folder.", ("out", target));
        if (!intoFolder && OutFileGuard.Prepare(target, request.Force, source).Refusal is { } early)
            return CommandOutcome<ProjectExportedResponse>.Refused(early);
        if (intoFolder && OutFileGuard.CheckDirectory(target, source) is { } confined)
            return CommandOutcome<ProjectExportedResponse>.Refused(confined);

        var staging = Directory.CreateTempSubdirectory("motif-fwbackup-").FullName;
        try
        {
            FieldWorksBackup.Created created;
            // LibLCM's writer saves and writes into the project (ProjectBackupService.cs:54-103): no read-only open, so it takes the lease.
            var opened = ProjectStoreCommand.RunOperation(source, () =>
            {
                // Held from before the open, because the writer saves the project.
                var (lease, leaseRefusal) = ProjectLeaseRefusal.Acquire(source);
                if (lease is null) return CommandOutcome<FieldWorksBackup.Created>.Refused(leaseRefusal!);
                using var _ = lease;
                try
                {
                    return CommandOutcome<FieldWorksBackup.Created>.Success(FieldWorksBackup.Create(source, lease,
                        new FieldWorksBackup.Extras(request.Comment, request.IncludeConfigurationSettings,
                            request.IncludeLinkedFiles, request.IncludeSupportingFiles, request.IncludeSpellCheckAdditions,
                            request.IncludeSendReceiveData), staging, "Motif " + MotifProductVersion.CurrentText));
                }
                catch (ProjectModelOlderException exception)
                {
                    return CommandOutcome<FieldWorksBackup.Created>.Refused(new Refusal(RefusalCodes.ProjectUnloadable,
                        FailureReason.Refused, exception.Message, new Dictionary<string, string> { ["projectPath"] = source }));
                }
                catch (Exception exception) when (exception is FwBackupException or InvalidDataException or IOException or
                UnauthorizedAccessException)
                {
                    return CommandOutcome<FieldWorksBackup.Created>.Refused(new Refusal(RefusalCodes.ProjectBackupFailed,
                        FailureReason.Refused, "FieldWorks's backup writer could not finish, so no .fwbackup was written. " +
                        exception.Message, new Dictionary<string, string> { ["projectPath"] = source }));
                }
            });
            if (!opened.Succeeded) return CommandOutcome<ProjectExportedResponse>.Refused(opened.Refusal!);
            created = opened.Value!;

            var final = intoFolder ? Path.Combine(target, Path.GetFileName(created.Path)) : target;
            var refusal = OutFileGuard.WriteWith(final, request.Force, source, temporary => File.Copy(created.Path, temporary, true));
            if (refusal is not null) return CommandOutcome<ProjectExportedResponse>.Refused(refusal);
            var included = new List<string>();
            if (request.IncludeConfigurationSettings) included.Add("configuration-settings");
            if (request.IncludeLinkedFiles) included.Add("linked-files");
            if (request.IncludeSupportingFiles) included.Add("supporting-files");
            if (request.IncludeSpellCheckAdditions) included.Add("spell-check-additions");
            if (request.IncludeSendReceiveData) included.Add("send-receive-data");
            return CommandOutcome<ProjectExportedResponse>.Success(new ProjectExportedResponse(
                source, final, new FileInfo(final).Length, included, created.SkippedFiles));
        }
        finally
        {
            try { Directory.Delete(staging, true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static CommandOutcome<ProjectExportedResponse> Refused(string code, FailureReason reason, string message,
        params (string Key, string? Value)[] facts) =>
        CommandOutcome<ProjectExportedResponse>.Refused(new Refusal(code, reason, message,
            facts.Where(fact => fact.Value is not null).ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal)));
}
