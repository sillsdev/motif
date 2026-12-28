using System.Resources;

namespace SIL.Motif.Cli.Rendering;

internal static class CliStrings
{
    private static readonly ResourceManager Resources = new("SIL.Motif.Cli.Rendering.CliStrings", typeof(CliStrings).Assembly);

    internal static string StoreBackupFormat => Resources.GetString(nameof(StoreBackupFormat))!;
    internal static string StoreRestorePointFormat => Resources.GetString(nameof(StoreRestorePointFormat))!;
    internal static string StoreRestorePointKeptFormat => Resources.GetString(nameof(StoreRestorePointKeptFormat))!;
    internal static string StoreRestoreFormat => Resources.GetString(nameof(StoreRestoreFormat))!;
    internal static string StoreRelocateFormat => Resources.GetString(nameof(StoreRelocateFormat))!;
    internal static string StoreRelocateOldStillExists => Resources.GetString(nameof(StoreRelocateOldStillExists))!;
    internal static string StoreRelocateTransferredTagFormat => Resources.GetString(nameof(StoreRelocateTransferredTagFormat))!;
    internal static string StoreRelocateUnchangedFormat => Resources.GetString(nameof(StoreRelocateUnchangedFormat))!;
    internal static string WorkerStopStopped => Resources.GetString(nameof(WorkerStopStopped))!;
    internal static string WorkerStopSkipped => Resources.GetString(nameof(WorkerStopSkipped))!;
    internal static string WorkerStopNoneForRoot => Resources.GetString(nameof(WorkerStopNoneForRoot))!;
    internal static string WorkerStopNoneForProject => Resources.GetString(nameof(WorkerStopNoneForProject))!;
    internal static string StorePruneFormat => Resources.GetString(nameof(StorePruneFormat))!;
    internal static string StorePruneSizeIncomplete => Resources.GetString(nameof(StorePruneSizeIncomplete))!;
    internal static string StorePruneIncomplete => Resources.GetString(nameof(StorePruneIncomplete))!;
    internal static string StorePruneKeptAssessments => Resources.GetString(nameof(StorePruneKeptAssessments))!;
    internal static string StorePruneKeptRuns => Resources.GetString(nameof(StorePruneKeptRuns))!;
    internal static string StorePruneTrialEvidenceFormat => Resources.GetString(nameof(StorePruneTrialEvidenceFormat))!;
    internal static string StorePruneSidecarOverBudget => Resources.GetString(nameof(StorePruneSidecarOverBudget))!;
    internal static string StorePruneKeptUserData => Resources.GetString(nameof(StorePruneKeptUserData))!;
    internal static string StorePruneUserDataFormat => Resources.GetString(nameof(StorePruneUserDataFormat))!;
    internal static string StorePrunePlanFormat => Resources.GetString(nameof(StorePrunePlanFormat))!;
    internal static string StorePrunePlanGroup => Resources.GetString(nameof(StorePrunePlanGroup))!;
    internal static string StorePrunePlanRetained => Resources.GetString(nameof(StorePrunePlanRetained))!;
    internal static string StorePruneOverBudget => Resources.GetString(nameof(StorePruneOverBudget))!;
    internal static string StorePrunePlanMissing => Resources.GetString(nameof(StorePrunePlanMissing))!;
    internal static string StorePrunePlanFile => Resources.GetString(nameof(StorePrunePlanFile))!;
    internal static string StorePrunePlanHolderKept => Resources.GetString(nameof(StorePrunePlanHolderKept))!;
    internal static string StorePrunePlanHolders => Resources.GetString(nameof(StorePrunePlanHolders))!;
    internal static string StorePruneHolderFormat => Resources.GetString(nameof(StorePruneHolderFormat))!;
    internal static string StorePrunePlanMore => Resources.GetString(nameof(StorePrunePlanMore))!;
    internal static string StorePrunePlanNoRetainer => Resources.GetString(nameof(StorePrunePlanNoRetainer))!;
}
