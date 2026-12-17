using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Commands;

/// <summary>The refusal a command gives when another caller holds the project's lease.</summary>
internal static class ProjectLeaseRefusal
{
    internal static Refusal Busy(string projectPath, bool offerWait = false, TimeSpan? waited = null)
    {
        var holder = ProjectApplyLease.ReadHolder(projectPath);
        var detail = new Dictionary<string, string>(StringComparer.Ordinal) { ["fwDataPath"] = projectPath };
        if (holder is { Length: > 0 }) detail["holder"] = holder;
        var message = "Another Motif command is changing this project" +
            (holder is { Length: > 0 } ? " (held by process " + holder + ")" : "") + "." +
            (waited is { } w ? " It was still running after " + w.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s. " : " ") +
            "Repeat the same command when it finishes" +
            (offerWait ? ", or add --lock-wait-timeout-ms <ms> to wait for it." : ".");
        return new("apply.in-progress", FailureReason.Busy, message, detail);
    }

    /// <summary>
    /// Takes the project's lease, or says why not: busy gives <c>apply.in-progress</c>, and a folder that cannot hold the lease
    /// file gives <c>project.unloadable</c> rather than an exception.
    /// </summary>
    internal static (ProjectApplyLease? Lease, Refusal? Refusal) Acquire(string projectPath)
    {
        try
        {
            return ProjectApplyLease.TryAcquire(projectPath) is { } lease ? (lease, null) : (null, Busy(projectPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, new Refusal(RefusalCodes.ProjectUnloadable, FailureReason.Refused,
                "Motif could not take its lock on the project, so it did not change it.",
                new Dictionary<string, string> { ["fwDataPath"] = projectPath, ["exceptionDetail"] = exception.Message }));
        }
    }

    /// <summary>The one refusal for a live write that met a project saved by an older FieldWorks.</summary>
    internal static Refusal OlderModel(string projectPath, ProjectModelOlderException exception) =>
        new(RefusalCodes.ProjectUnloadable, FailureReason.Refused, exception.Message,
            new Dictionary<string, string> { ["fwDataPath"] = projectPath });
}
