using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Assess;

/// <summary>An isolated, verified copy for opening an Assessment source with LibLCM.</summary>
public sealed class AssessmentSourceScratch : IDisposable
{
    private readonly string _directory;

    private AssessmentSourceScratch(string directory)
    {
        _directory = directory;
        Copy = new PrivateProjectCopy(System.IO.Path.Combine(directory, "source.fwdata"));
    }

    /// <summary>The isolated FieldWorks project copy.</summary>
    public PrivateProjectCopy Copy { get; }

    /// <summary>The isolated FieldWorks project file.</summary>
    public string Path => Copy.FwDataPath;

    /// <summary>Creates a source copy verified against the recorded digest.</summary>
    public static AssessmentSourceScratch Create(string source, string digest)
    {
        var scratch = new AssessmentSourceScratch(Directory.CreateTempSubdirectory("motif-assessment-source-").FullName);
        try
        {
            AssessmentSourceFolders.Copy(source, scratch.Path);
            if (BatchInvocationEvidence.DigestSource(scratch.Path) != digest)
                throw new InvalidDataException("The isolated Assessment source does not match its recorded bytes.");
            return scratch;
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
    }

    /// <summary>Removes the private copy and its generated side files.</summary>
    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
