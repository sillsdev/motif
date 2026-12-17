using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
namespace SIL.Motif.Commands;

/// <summary>The two Guide reads every Guide-writing command shares: the write guard and a read of the Baseline copy.</summary>
internal static class GuideBaseline
{
    internal static CommandOutcome<T>? Guard<T>(string projectPath, string what) where T : class
    {
        var list = Queries.GdrQuery.ListWhole(new GdrListRequest(projectPath));
        if (!list.Succeeded) return CommandOutcome<T>.Refused(list.Refusal!);
        if (!list.Value!.HasBaseline)
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.GdrNoBaseline, FailureReason.NotFound,
                Queries.BaselineAdvice.Missing($"This project has no Baseline yet, so it cannot {what}.", projectPath)));
        if (list.Value.UsesOldListName)
            return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.GdrListNotWritable, FailureReason.Refused,
                "The Guide list is still named 'Grammar Design Records', which Motif reads but does not change. Rename it 'Grammar Guide' in FieldWorks first."));
        return null;
    }

    /// <summary>Runs <paramref name="read"/> on the Baseline copy.</summary>
    internal static T? ReadBaseline<T>(string projectPath, Func<LcmCache, string, T> read, out Refusal? refused, bool absentWhenNoBaseline = false, Action<bool>? onStale = null)
    {
        Refusal? problem = null;
        var value = default(T);
        var outcome = ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<string>.Success(""), (database, project) =>
            {
                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null)
                {
                    // An Apply retires the current Baseline; the latest captured one is then older than the project.
                    if (new BaselineRepository(database).GetLatestCaptured(ProjectWorkspaceKey.Compute(project)) is not null) onStale?.Invoke(true);
                    if (!absentWhenNoBaseline)
                        problem = new Refusal(RefusalCodes.GdrNoBaseline, FailureReason.NotFound,
                            Queries.BaselineAdvice.Missing("This project has no Baseline yet.", projectPath));
                    return CommandOutcome<string>.Success("");
                }
                if (!File.Exists(baseline.FwDataPath))
                {
                    problem = new Refusal(RefusalCodes.GdrBaselineUnavailable, FailureReason.StoreInconsistent,
                        "The exact Baseline file is unavailable. Capture a new Baseline to read its Grammar Guide.");
                    return CommandOutcome<string>.Success("");
                }
                onStale?.Invoke(Queries.GdrQuery.IsStale(project, baseline));
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                try { value = read(reader.Cache, Path.GetFileNameWithoutExtension(projectPath)); }
                catch (GdrRefusalException exception) { problem = exception.Refusal; }
                catch (GdrSectionAmbiguousException exception) { problem = new Refusal(exception.Code, exception.Reason, exception.Message); }
                return CommandOutcome<string>.Success("");
            });
        refused = outcome.Succeeded ? problem : outcome.Refusal;
        return value;
    }
}
