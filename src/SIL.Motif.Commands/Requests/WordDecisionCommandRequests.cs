namespace SIL.Motif.Commands.Requests;

/// <summary>A request to import a decisions file.</summary>
/// <param name="FwDataPath">The project.</param>
/// <param name="FilePath">The JSONL file, one decision a line.</param>
/// <param name="Source">The Source of the rows that name none.</param>
/// <param name="Draft">The Draft to add the operations to; without it nothing is staged.</param>
/// <param name="Strict">Stage nothing when any row is refused.</param>
/// <param name="ReportPath">Where to write one line per row.</param>
public sealed record ImportWordDecisionsRequest(string FwDataPath, string FilePath, string? Source = null,
    string? Draft = null, bool Strict = false, string? ReportPath = null);

/// <summary>A request to write the decisions Motif's store holds into a decisions file.</summary>
/// <param name="FwDataPath">The project.</param>
/// <param name="FilePath">The file to write.</param>
/// <param name="From">Where the decisions come from; only "store".</param>
/// <param name="Force">Replace a file that is there.</param>
public sealed record ExportWordDecisionsRequest(string FwDataPath, string FilePath, string From, bool Force = false);
