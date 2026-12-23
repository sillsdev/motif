using System.Text.Json.Serialization;
using SIL.Motif.Contract.Baselines;

namespace SIL.Motif.Contract.Responses;

/// <summary>A scratch copy of a project that has its own Motif store.</summary>
/// <param name="SourcePath">The full path of the project that was copied.</param>
/// <param name="FwDataPath">The full path of the copy's <c>.fwdata</c>.</param>
/// <param name="Baseline">The Baseline captured from the copy, or null when the source's store was copied.</param>
/// <param name="CopiedFiles">The files written beside the copy, as paths relative to its folder.</param>
/// <param name="Tag">The copy's own project tag on this machine, chosen before anything was copied.</param>
public sealed record ProjectCopiedResponse(
    string SourcePath,
    string FwDataPath,
    BaselineToken? Baseline,
    IReadOnlyList<string> CopiedFiles,
    string Tag)
{
    /// <summary>The bytes of all the files written, when the source's store was copied.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CopiedBytes { get; init; }
}
