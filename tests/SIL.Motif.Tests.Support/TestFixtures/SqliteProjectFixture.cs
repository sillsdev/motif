using SIL.Motif.Host;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>A scratch directory with an empty <c>.fwdata</c> marker so store-only tests open a real SQLite database without booting <c>LcmCache</c>.</summary>
public sealed class SqliteProjectFixture : IDisposable
{
    public string Root { get; } = MachineScope.UniqueScratch("motif-sqlite-project-");
    public string Project { get; }

    public SqliteProjectFixture()
    {
        Directory.CreateDirectory(Root);
        Project = Path.Combine(Root, "project.fwdata");
        File.WriteAllText(Project, string.Empty);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
