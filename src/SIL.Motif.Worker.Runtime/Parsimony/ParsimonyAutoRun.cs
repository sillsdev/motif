using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Parsimony;

/// <summary>Queues the Baseline side of a Parsimony comparison ahead of a candidate run.</summary>
public static class ParsimonyAutoRun
{
    internal const string BaselineBundleNotePrefix = "baseline-bundle:";

    /// <summary>The note that marks, and dedupes, the Baseline-side prebuild of one Baseline token.</summary>
    internal static string BaselineBundleNote(BaselineToken baseline) =>
        BaselineBundleNotePrefix + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(EvidenceBundlePipeline.TokenJson(baseline))))[..16];

    /// <summary>
    /// Queues, once per Baseline token, the Baseline-side bundle in the automatic job's own scope (project-approved)
    /// and measure set (the Grammar group), so a candidate run finds a reusable before side. Called as soon as Capture completes (and again, harmlessly, when a
    /// Dry Run starts); the job has no delay, and the claim order puts it behind any Trial or candidate job.
    /// </summary>
    /// <param name="database">The project's store.</param>
    /// <param name="projectKey">The project's workspace key.</param>
    /// <param name="baseline">The current published Baseline.</param>
    /// <param name="parserPath">The PanGloss executable the job is pinned to.</param>
    /// <returns>The new job's id, or null when one for this token already exists or is not needed.</returns>
    public static string? EnqueueBaselineBundle(MotifDatabase database, string projectKey, BaselineToken baseline,
        string? parserPath)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(baseline);
        if (parserPath is null) return null;
        var note = BaselineBundleNote(baseline);
        var jobs = new JobRepository(database);
        var ids = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
        var input = JsonSerializer.Serialize(new ParsimonyJobInput(ids[0],
            new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null), null, ids, note),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        var created = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return jobs.CreateOncePerNote(new JobRecord(CanonicalId.Mint("job/").Value, projectKey,
            ParsimonyJobHandler.JobKind, JobStatus.Queued, 1, JobParserPin.Stamp(input, parserPath), null, created,
            created, null, null), note)?.JobId;
    }
}
