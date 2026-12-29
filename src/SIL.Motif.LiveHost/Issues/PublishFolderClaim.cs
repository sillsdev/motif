namespace SIL.Motif.LiveHost.Issues;

/// <summary>Holds a destination folder for one publish, so that two cannot mix their files in it.</summary>
public static class PublishFolderClaim
{
    public const string FileName = ".motif-publish.lock";

    /// <summary>The claim on an existing folder that holds nothing else, or null when it cannot be had.</summary>
    public static IDisposable? TryTake(string folder)
    {
        FileStream held;
        try
        {
            held = new FileStream(Path.Combine(folder, FileName), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException) { return null; }
        if (Directory.EnumerateFileSystemEntries(folder).All(entry => Path.GetFileName(entry) == FileName)) return held;
        held.Dispose();
        return null;
    }
}
