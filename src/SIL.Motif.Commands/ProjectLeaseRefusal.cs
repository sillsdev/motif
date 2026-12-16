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
        var message = "Another Apply or pending change is in progress for this project" +
            (holder is { Length: > 0 } ? " (held by process " + holder + ")" : "") + "." +
            (waited is { } w ? " It was still running after " + w.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s. " : " ") +
            "Repeat the same command when it finishes" +
            (offerWait ? ", or add --lock-wait-timeout-ms <ms> to wait for it." : ".");
        return new("apply.in-progress", FailureReason.Busy, message, detail);
    }
}
