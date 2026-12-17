using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Names the private Trial copy by durable job identity.</summary>
public static class TrialScratchPath
{
    /// <summary>Returns the root directory that holds private Trial copies.</summary>
    public static string Root => MotifDataPaths.TrialScratchRoot;

    /// <summary>Returns the per-job scratch directory under the system temporary folder.</summary>
    public static string ForJob(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jobId))).ToLowerInvariant();
        return Path.Combine(Root, name);
    }

    /// <summary>Finds the one FieldWorks project file saved in a Trial scratch directory.</summary>
    public static string? ProjectFile(string scratchRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);
        if (!Directory.Exists(scratchRoot)) return null;
        var projects = Directory.EnumerateFiles(scratchRoot, "*.fwdata", SearchOption.AllDirectories).ToArray();
        return projects.Length == 1 ? projects[0] : null;
    }

    /// <summary>Finds the one private FieldWorks project copy saved in a Trial scratch directory for <paramref name="jobId"/>.</summary>
    public static PrivateProjectCopy? ProjectCopyForJob(string jobId) =>
        ProjectFile(ForJob(jobId)) is { } path ? new PrivateProjectCopy(path) : null;
}
