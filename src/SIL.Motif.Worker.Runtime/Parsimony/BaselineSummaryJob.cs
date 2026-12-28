using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>
/// The job that keeps a Baseline's Parsimony summary beside it after a capture, so a Trial has it ready. It writes
/// only that small file, and it is advisory: a summary it cannot make is made by the Trial that needs it.
/// </summary>
public static class BaselineSummaryJob
{
    /// <summary>The job's kind.</summary>
    public const string JobKind = "parsimony-summary";

    /// <summary>Queues the summary of one Baseline, once per Baseline token.</summary>
    /// <param name="database">The project's store.</param>
    /// <param name="projectKey">The project's workspace key.</param>
    /// <param name="baseline">The current published Baseline.</param>
    /// <param name="parserPath">The PanGloss executable the job is pinned to.</param>
    /// <returns>The new job's id, or null when one for this token already exists or there is no parser.</returns>
    public static string? Enqueue(MotifDatabase database, string projectKey, BaselineToken baseline,
        string? parserPath)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(baseline);
        if (parserPath is null) return null;
        var note = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(EvidenceBundlePipeline.TokenJson(baseline))))[..16];
        var created = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return new JobRepository(database).CreateOncePerNote(new JobRecord(CanonicalId.Mint("job/").Value, projectKey,
            JobKind, JobStatus.Queued, 1, JobParserPin.Stamp(JsonSerializer.Serialize(new { note }), parserPath),
            null, created, created, null, null), note)?.JobId;
    }

    /// <summary>Summarises the current Baseline, unless it already has its summary.</summary>
    internal static async Task<JobOutcome?> RunAsync(BaselineRepository baselines, string projectKey,
        IPanGlossInvoker invoker, string parserPath, CancellationToken cancellationToken)
    {
        if (baselines.GetCurrentPublished(projectKey) is not { } baseline ||
            BaselineParsimonyFile.Read(baseline.FwDataPath, baseline.Token, parserPath) is not null)
            return new JobOutcome(JobStatus.Completed);
        try
        {
            HumanJudgmentLineageProjection rulings;
            using (var scratch = new BaselineScratchFactory().OpenSingleUse(baseline.FwDataPath))
                rulings = JudgmentLineageResolver.Resolve(HumanJudgmentReader.Read(scratch.PeekCache()!));
            var result = await BaselineParsimonyFile.ReadOrRunAsync(invoker, parserPath, new ParsimonySummaryRequest(
                baseline.FwDataPath, baseline.Token, rulings, Automatic: true), cancellationToken)
                .ConfigureAwait(false);
            // A cancelled parser run comes back as a failure; the job is cancelled, not done.
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Failure is PanGlossOutcome.Unavailable { SlotsBusy: true } busy)
                return new JobOutcome(JobStatus.Failed, JobFailureCategory.Infrastructure,
                    JsonSerializer.Serialize(new { detail = busy.Detail }));
            return new JobOutcome(JobStatus.Completed, ResultJson: result.Failure is { } failure
                ? JsonSerializer.Serialize(new { notKept = failure.Message }) : null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new JobOutcome(JobStatus.Completed,
                ResultJson: JsonSerializer.Serialize(new { notKept = exception.Message }));
        }
    }
}
