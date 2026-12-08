namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Where the checkout's source files are, found at run time from the test assembly's folder so the compiled
/// assemblies are identical in every worktree and a restored build seed stays valid.
/// </summary>
public static class SourceTree
{
    private static readonly Lazy<string> RootDirectory = new(FindRoot);

    /// <summary>The folder holding <c>Motif.sln</c>, the checkout root.</summary>
    public static string Root => RootDirectory.Value;

    /// <summary>A path inside a test project's own folder, such as its golden files.</summary>
    public static string TestProject(string project, params string[] relative) =>
        Path.Combine([Root, "tests", project, .. relative]);

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException($"No Motif.sln above {AppContext.BaseDirectory}; the tests read the checkout's source files.");
    }
}
