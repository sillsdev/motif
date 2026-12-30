using SIL.Motif.Host.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Jobs;

/// <summary>The grammar-health report and, when requested on the same invocation, its grammar-facts artifact.</summary>
internal sealed record TrialGrammarCheckResult(GrammarCheckResponse? Response,
    PanGlossFactsArtifact? Facts = null, AssessmentArtifactLease? FactsLease = null, bool ReadInPart = false);

/// <summary>Runs the whole-grammar check a Trial stores beside its Assessment.</summary>
internal static class TrialGrammarCheck
{
    private const string UnsupportedFactsContractMessage = "grammar-facts and context identity";

    private static bool IsUnsupportedFactsContract(string message) =>
        message.Contains(UnsupportedFactsContractMessage, StringComparison.Ordinal) ||
        message.Contains("does not declare 'grammar-health --facts-", StringComparison.Ordinal) ||
        message.Contains("declares 'grammar-health --facts-", StringComparison.Ordinal) ||
        message.Contains("does not accept a value for 'grammar-health --facts-", StringComparison.Ordinal);

    /// <summary>Runs <c>pangloss grammar-health</c> on the Trial's scratch grammar and reads its report.</summary>
    /// <param name="invoker">Runs PanGloss.</param>
    /// <param name="label">Names the run in the invoker's diagnostics.</param>
    /// <param name="storedAnalyses">How much of the stored-analysis comparison the check runs.</param>
    /// <param name="grammarPath">The scratch project the check reads.</param>
    /// <param name="projectName">The FieldWorks project name PanGloss puts in its deep links.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <param name="onAdmissionWait">Reports actual waits for machine parser capacity.</param>
    /// <param name="snapshotPath">This Trial's optional snapshot output for its Assessment.</param>
    /// <returns>The grammar-health response, or null when the parser reports no response.</returns>
    internal static async Task<GrammarCheckResponse?> RunAsync(IPanGlossInvoker invoker, string label,
        StoredAnalysisComparison storedAnalyses, string grammarPath, string projectName,
        CancellationToken cancellationToken, Action<bool>? onAdmissionWait = null, string? snapshotPath = null) =>
        (await RunCoreAsync(invoker, label, storedAnalyses, grammarPath, projectName, cancellationToken,
            onAdmissionWait, snapshotPath, factsContextJson: null).ConfigureAwait(false)).Response;

    /// <summary>
    /// Runs <c>pangloss grammar-health</c> once with both <c>--snapshot-out</c> and <c>--facts-out --facts-light</c>
    /// so the Trial shares one FieldWorks import and compile between grammar health, Assessment, and Parsimony.
    /// Falls back once without facts if the installed parser does not declare the facts contract.
    /// </summary>
    internal static async Task<TrialGrammarCheckResult> RunWithFactsAsync(IPanGlossInvoker invoker, string label,
        StoredAnalysisComparison storedAnalyses, string grammarPath, string projectName,
        string snapshotPath, string factsContextJson, CancellationToken cancellationToken,
        Action<bool>? onAdmissionWait = null)
    {
        var result = await RunCoreAsync(invoker, label, storedAnalyses, grammarPath, projectName, cancellationToken,
            onAdmissionWait, snapshotPath, factsContextJson).ConfigureAwait(false);
        return result;
    }

    private static async Task<TrialGrammarCheckResult> RunCoreAsync(IPanGlossInvoker invoker, string label,
        StoredAnalysisComparison storedAnalyses, string grammarPath, string projectName,
        CancellationToken cancellationToken, Action<bool>? onAdmissionWait, string? snapshotPath,
        string? factsContextJson)
    {
        var outcome = await invoker.RunAsync(
            new PanGlossRequest.GrammarHealth(grammarPath, projectName, storedAnalyses)
            {
                Shadowed = true,
                OnAdmissionWait = onAdmissionWait,
                SnapshotPath = snapshotPath,
                FactsContextJson = factsContextJson,
                FactsLight = factsContextJson is not null,
            }, label, cancellationToken)
            .ConfigureAwait(false);
        // Older or fake parsers that do not advertise the facts contract still run ordinary grammar health.
        if (factsContextJson is not null && outcome is PanGlossOutcome.Unavailable unavailable &&
            !unavailable.SlotsBusy && IsUnsupportedFactsContract(unavailable.Message))
        {
            return await RunCoreAsync(invoker, label, storedAnalyses, grammarPath, projectName, cancellationToken,
                onAdmissionWait, snapshotPath, factsContextJson: null).ConfigureAwait(false);
        }
        // A cancelled run is thrown as a cancellation, so the caller can tell its own cancel from the queue closing.
        if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (outcome is PanGlossOutcome.TimedOut) throw new TimeoutException(outcome.Message);
        // A busy slot fails the job; reported as a check that did not run, the job would carry on.
        if (outcome is PanGlossOutcome.Unavailable { SlotsBusy: true })
            throw new AssessorUnavailableException("pangloss", outcome.Message) { SlotsBusyDetail = outcome.Message };
        PanGlossFactsArtifact? facts = null;
        AssessmentArtifactLease? factsLease = null;
        var readInPart = false;
        string output;
        switch (outcome)
        {
            case PanGlossOutcome.Completed completed:
                output = completed.Output;
                facts = completed.Facts;
                factsLease = completed.FactsArtifactLease;
                readInPart = completed.ReadInPart;
                break;
            case PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.ParserRefusal } refused
                when !string.IsNullOrWhiteSpace(refused.StandardOutput):
                output = refused.StandardOutput;
                break;
            default:
                throw (outcome is PanGlossOutcome.MemoryLimit or PanGlossOutcome.Refused
                    { FailureCategory: JobFailureCategory.ParserKilled or JobFailureCategory.OutOfMemory }
                    ? new AssessorUnavailableException("pangloss", outcome.Message)
                    {
                        ParserRefusal = outcome as PanGlossOutcome.Refused,
                        MemoryKill = (outcome as PanGlossOutcome.MemoryLimit)?.Kill,
                    }
                    : new InvalidOperationException(outcome.Message));
        }
        try
        {
            var response = GrammarHealthReportReader.ReadResponse(output, shadowedRequested: true);
            if (response is null)
            {
                factsLease?.Dispose();
                return new TrialGrammarCheckResult(null);
            }
            return new TrialGrammarCheckResult(response, facts, factsLease, readInPart);
        }
        catch
        {
            factsLease?.Dispose();
            throw;
        }
    }
}
