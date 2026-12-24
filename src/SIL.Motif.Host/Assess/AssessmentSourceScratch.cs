using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// An isolated, verified folder for opening an Assessment source with LibLCM. The source's <c>.fwdata</c> is
/// hard-linked there, so nothing may save the project opened from it.
/// </summary>
public sealed class AssessmentSourceScratch : IDisposable
{
    private readonly ScratchFolder _folder;

    private AssessmentSourceScratch(ScratchFolder folder)
    {
        _folder = folder;
        Copy = new PrivateProjectCopy(System.IO.Path.Combine(folder.Path, "source.fwdata"));
    }

    /// <summary>The isolated FieldWorks project.</summary>
    public PrivateProjectCopy Copy { get; }

    /// <summary>The isolated FieldWorks project file.</summary>
    public string Path => Copy.FwDataPath;

    /// <summary>
    /// Stages a source Motif wrote and will not write in place, verified against the recorded digest.
    /// </summary>
    /// <exception cref="Baselines.BaselineStagingException">The filesystem refused the hard link.</exception>
    public static AssessmentSourceScratch Create(string source, string digest) => Create(source, digest, null);

    /// <summary><see cref="Create(string, string)"/> with the link step replaced.</summary>
    internal static AssessmentSourceScratch Create(string source, string digest, Func<string, string, int>? hardLink)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("The Assessment source was not found.", source);
        var scratch = new AssessmentSourceScratch(ScratchCopies.LendForLink("assessment-source", source));
        try
        {
            AssessmentSourceFolders.Link(source, scratch.Path, hardLink);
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

    /// <summary>Removes the private folder, its link and its generated side files.</summary>
    public void Dispose() => _folder.Dispose();
}
