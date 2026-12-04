using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Adds to a Proposal's detail the value the saved project holds now for each field a change touches, so a person
/// can read "old to new" before any Dry Run or Trial exists.
/// </summary>
internal static class ProposalCurrentValues
{
    /// <summary>
    /// Returns <paramref name="detail"/> with each merge operation's <c>Entries</c> and, when <paramref name="content"/> is given,
    /// each operation's <c>Current</c>, from one read of the saved project; or with the reason none could be read.
    /// </summary>
    internal static ProposalDetailProjection Attach(MotifDatabase database, ProjectLocator project,
        ProposalDetailProjection detail, SIL.Motif.Contract.Model.Proposal? content)
    {
        if (content is null && ProposalEntryLabels.Wanted(detail).Count == 0) return detail;
        try
        {
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            var (values, labels) = ProjectReadCache.ReadCurrent(project, baseline,
                File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks,
                (cache, _) => (content is null ? null : FootprintProbe.ReadCurrentValues(cache, content), ProposalEntryLabels.Read(cache, detail)));
            detail = ProposalEntryLabels.Apply(detail, labels, null);
            if (values is null) return detail;
            return detail with
            {
                Operations = detail.Operations.Select(operation => values.TryGetValue(operation.OperationId, out var effects)
                    ? operation with
                    {
                        Current = effects.Select(effect =>
                            new CurrentFieldValue(effect.CanonicalId.Value, effect.Field, effect.Before)).ToArray(),
                    }
                    : operation).ToArray(),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ProjectSavingException or ProjectBaselineBusyException
            or SIL.LCModel.LcmFileLockedException or SIL.Motif.Projection.ProjectWritingSystemsUnavailableException)
        {
            var reason = "The saved project could not be read: " + ex.Message;
            detail = ProposalEntryLabels.Apply(detail, null, reason);
            return content is null ? detail : detail with { CurrentUnavailable = reason };
        }
    }
}
