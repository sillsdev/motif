namespace SIL.Motif.Host.Assess;

/// <summary>
/// The writing-system definitions that travel with a retained Assessment source. A FieldWorks project is its
/// <c>.fwdata</c> plus its <c>WritingSystemStore/*.ldml</c>; the parser reads the default vernacular's exemplar
/// characters from those files, so a source copy without them parses and digests differently from the project.
/// </summary>
public static class AssessmentSourceCompanions
{
    private const string Store = "WritingSystemStore";

    /// <summary>The directory holding the LDML copied beside a retained source file.</summary>
    public static string DirectoryOf(string retainedSource) => retainedSource + ".ws";

    /// <summary>Copies the project's <c>WritingSystemStore/*.ldml</c> beside a retained copy of its <c>.fwdata</c>.</summary>
    public static void Capture(string projectFwData, string retainedSource)
    {
        var from = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectFwData))!, Store);
        CopyLdml(from, DirectoryOf(retainedSource));
    }

    /// <summary>Places a retained source's LDML in the <c>WritingSystemStore</c> beside a scratch copy of its <c>.fwdata</c>.</summary>
    public static void Restore(string retainedSource, string scratchFwData) =>
        CopyLdml(DirectoryOf(retainedSource), Path.Combine(Path.GetDirectoryName(Path.GetFullPath(scratchFwData))!, Store));

    private static void CopyLdml(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        var files = Directory.EnumerateFiles(from, "*.ldml", SearchOption.TopDirectoryOnly).ToArray();
        if (files.Length == 0) return;
        Directory.CreateDirectory(to);
        foreach (var file in files) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
    }
}
