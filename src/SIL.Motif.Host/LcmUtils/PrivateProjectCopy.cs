using SIL.Motif.Host;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// The <c>.fwdata</c> path of a private copy Motif made for scratch use, distinct at compile time from a live
/// project path so <see cref="FwDataProjectLoader.LoadScratchCache"/> cannot open and upgrade a live project in place.
/// </summary>
public sealed record PrivateProjectCopy
{
    internal PrivateProjectCopy(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        FwDataPath = MachineScope.FullPath(fwDataPath);
    }

    /// <summary>Full path to the copied <c>.fwdata</c> file.</summary>
    public string FwDataPath { get; }

    /// <inheritdoc />
    public override string ToString() => FwDataPath;
}
