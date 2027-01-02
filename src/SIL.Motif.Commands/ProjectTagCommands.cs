using SIL.Motif.Host;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Reads or changes a project's machine-local tag through the person CLI.</summary>
public static class ProjectTagCommands
{
    /// <summary>Reads a project's tag, assigning its default when the project is new to this machine.</summary>
    public static CommandOutcome<ProjectTagResponse> Read(ReadProjectTagRequest request) =>
        Read(request, RunnerOptions.ResolveRoot());

    /// <summary>Reads a project's tag under a test's isolated managed root.</summary>
    public static CommandOutcome<ProjectTagResponse> Read(ReadProjectTagRequest request, string managedRoot)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(request.ProjectPath, project =>
        {
            var tag = KnownProjectRecorder.ReadTag(managedRoot, project);
            return tag is null
                ? CommandOutcome<ProjectTagResponse>.Refused(new Refusal(RefusalCodes.ProjectTagUnavailable,
                    FailureReason.Refused,
                    "This project has no tag on this machine yet, because Motif has not registered it. Choose one with " +
                    "`project tag --set`.",
                    new Dictionary<string, string> { ["projectPath"] = project.FullFwDataPath }))
                : CommandOutcome<ProjectTagResponse>.Success(new ProjectTagResponse(tag));
        });
    }

    /// <summary>Sets a project's tag after checking its validity and uniqueness.</summary>
    public static CommandOutcome<ProjectTagResponse> Set(SetProjectTagRequest request) =>
        Set(request, RunnerOptions.ResolveRoot());

    /// <summary>Sets a project's tag under a test's isolated managed root.</summary>
    public static CommandOutcome<ProjectTagResponse> Set(SetProjectTagRequest request, string managedRoot)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(request.ProjectPath, project =>
        {
            var known = KnownProjectRecorder.SetTag(managedRoot, project, request.Tag);
            return CommandOutcome<ProjectTagResponse>.Success(new ProjectTagResponse(known.ProjectTag!));
        });
    }

    private static CommandOutcome<ProjectTagResponse> Run(
        string projectPath, Func<ProjectLocator, CommandOutcome<ProjectTagResponse>> action)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(projectPath))
            return CommandOutcome<ProjectTagResponse>.Refused(new Refusal(RefusalCodes.ProjectInvalid,
                FailureReason.InvalidArgument, $"Project file not found: '{Path.GetFileName(projectPath)}'.",
                new Dictionary<string, string> { ["projectPath"] = projectPath }));

        var fullPath = MachineScope.FullPath(projectPath);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        try
        {
            return action(project);
        }
        catch (ProjectTagException exception)
        {
            var code = exception.Problem switch
            {
                ProjectTagProblem.Invalid => RefusalCodes.ProjectTagInvalid,
                ProjectTagProblem.Taken => RefusalCodes.ProjectTagTaken,
                _ => RefusalCodes.ProjectTagUnavailable,
            };
            var reason = exception.Problem == ProjectTagProblem.Invalid
                ? FailureReason.InvalidArgument : FailureReason.Refused;
            Dictionary<string, string>? facts = exception.Tag.Length == 0 && exception.CollidingProjectPath is null
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (facts is not null)
            {
                if (exception.Tag.Length > 0) facts["tag"] = exception.Tag;
                if (exception.CollidingProjectPath is not null) facts["collidingProject"] = exception.CollidingProjectPath;
            }
            return CommandOutcome<ProjectTagResponse>.Refused(new Refusal(code, reason, exception.Message, facts));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or Microsoft.Data.Sqlite.SqliteException or ArgumentException)
        {
            return CommandOutcome<ProjectTagResponse>.Refused(new Refusal(RefusalCodes.ProjectTagUnavailable,
                FailureReason.Refused, "Motif could not use its machine store to read or set this project tag.",
                new Dictionary<string, string> { ["projectPath"] = projectPath, ["exceptionDetail"] = exception.Message }));
        }
    }
}
