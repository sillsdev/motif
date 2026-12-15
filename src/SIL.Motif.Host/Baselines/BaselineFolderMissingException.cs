namespace SIL.Motif.Host.Baselines;

/// <summary>
/// A read found the published Baseline folder gone: a newer capture replaced it and released it before the reader took
/// its lease. A command turns it into the Baseline-missing refusal; the next capture repairs it.
/// </summary>
public sealed class BaselineFolderMissingException(string fwDataPath)
    : FileNotFoundException("The published Baseline is no longer on disk.", fwDataPath);
