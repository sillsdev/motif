using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Baselines;

namespace SIL.Motif.Commands.Assess;

/// <summary>
/// An Assessment that only supplies missing Baseline rows. It parses its words as spelled on the Baseline a screen
/// read, and saves the rows without a retained invocation or run folder.
/// </summary>
/// <param name="Screened">The Baseline the screen read.</param>
internal sealed record BaselineRowRepairRun(BaselineToken Screened)
{
    // Never captures: a project saved since the screen has another grammar than the one screened.
    internal CommandOutcome<BaselineCaptureResponse> ScreenedBaseline(ProjectLocator project, BaselineRecord? current) =>
        current is null || current.Token != Screened ||
        File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks != current.SourceLastWriteUtc.UtcDateTime.Ticks
            ? CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                "assess.baseline-changed", FailureReason.StoreInconsistent,
                "The project was saved, or its Baseline replaced, after the screen read it."))
            : CommandOutcome<BaselineCaptureResponse>.Success(new BaselineCaptureResponse(
                current.Token, current.FwDataPath, current.SourceLastWriteUtc,
                File.Exists(project.FullFwDataPath + ".lock"), ReusedExistingBytes: true));
}
