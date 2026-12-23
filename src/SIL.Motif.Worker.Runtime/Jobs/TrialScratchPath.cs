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

    /// <summary>
    /// The project copy a Trial of <paramref name="jobId"/> saved for the project keyed <paramref name="workspaceKey"/>,
    /// or null when there is none. A store copied from another project carries that project's job ids, so a folder
    /// another workspace owns is not this project's Trial.
    /// </summary>
    public static string? ProjectFileForJob(string jobId, string workspaceKey)
    {
        var folder = ForJob(jobId);
        return IsForeign(folder, workspaceKey) ? null : ProjectFile(folder);
    }

    /// <summary><see cref="ProjectFileForJob"/> as a private project copy.</summary>
    public static PrivateProjectCopy? ProjectCopyForJob(string jobId, string workspaceKey) =>
        ProjectFileForJob(jobId, workspaceKey) is { } path ? new PrivateProjectCopy(path) : null;

    private const string OwnerFile = ".motif-owner";

    /// <summary>Records <paramref name="workspaceKey"/> as the owner of a scratch folder that has none.</summary>
    internal static void Claim(string directory, string workspaceKey)
    {
        var owner = Path.Combine(directory, OwnerFile);
        if (Directory.Exists(directory) && !File.Exists(owner)) File.WriteAllText(owner, workspaceKey);
    }

    /// <summary>The workspace key that owns a scratch folder, or null when it records none.</summary>
    internal static string? OwnerOf(string directory)
    {
        var owner = Path.Combine(directory, OwnerFile);
        try { return File.Exists(owner) ? File.ReadAllText(owner) : null; }
        // An owner that cannot be read is nobody a caller can claim to be.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Whether a scratch folder records an owner other than <paramref name="workspaceKey"/>.</summary>
    internal static bool IsForeign(string directory, string workspaceKey) =>
        OwnerOf(directory) is { } owner && owner != workspaceKey;

    /// <summary>Moves every folder <paramref name="oldKey"/> owns to <paramref name="newKey"/>, for a moved project.</summary>
    internal static void Reown(string oldKey, string newKey)
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var directory in Directory.EnumerateDirectories(Root))
                if (OwnerOf(directory) == oldKey) File.WriteAllText(Path.Combine(directory, OwnerFile), newKey);
        }
        // A folder left behind reads as another project's, and the age sweep removes it.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
