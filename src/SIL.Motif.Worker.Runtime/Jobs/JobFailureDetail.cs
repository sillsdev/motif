using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Builds a failed job's <c>ResultJson</c>: the user-facing message plus the exception's type and stack for diagnosis.</summary>
internal static class JobFailureDetail
{
    /// <summary>
    /// Returns JSON whose <c>detail</c> is <paramref name="exception"/>'s message (unchanged for users), with
    /// <c>exceptionType</c> and the full <c>exception</c> text (type, message, stack, inner exceptions) beside it.
    /// </summary>
    /// <param name="exception">What stopped the job.</param>
    /// <param name="trial">Whether the job is a Trial, which alone reuses the words it finished parsing.</param>
    public static string Serialize(Exception exception, bool trial = false)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return JsonSerializer.Serialize(new
        {
            code = Code(exception),
            detail = exception switch
            {
                OutOfMemoryException oom => MemoryBudget.Refusal(oom),
                AssessorUnavailableException { SlotsBusyDetail: { } busy } => SlotsBusyText(busy, trial),
                _ => exception.Message,
            },
            exceptionType = exception.GetType().FullName,
            exception = exception.ToString(),
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
    }

    /// <summary>What a job that never got a parser slot says: who held them, and how to run it again.</summary>
    internal static string SlotsBusyText(string holder, bool trial = false) =>
        holder + " Nothing is wrong with the project. " + (trial ? TrialReuse : "") +
        "Run it again with motif jobs requeue <jobId> --project <fwdata>.";

    private const string TrialReuse = "A Trial reuses words it finished parsing if the project and parser are " +
        "unchanged (kept 7 days); longer retries of stopped words run again. ";

    /// <summary>The outcome of a job whose handler saw the slots stay busy, with nothing recorded.</summary>
    internal static JobOutcome SlotsBusy(string holder) => new(JobStatus.Failed, JobFailureCategory.SlotsBusy,
        JsonSerializer.Serialize(new { code = RefusalCodes.PanGlossSlotsBusy, detail = SlotsBusyText(holder) }));

    internal static JobFailureCategory? Category(Exception exception) => exception switch
    {
        OutOfMemoryException => JobFailureCategory.OutOfMemory,
        AssessorUnavailableException { MemoryKill: not null } => JobFailureCategory.OutOfMemory,
        AssessorUnavailableException { ParserRefusal.FailureCategory: JobFailureCategory.ParserKilled } => JobFailureCategory.ParserKilled,
        AssessorUnavailableException { ParserRefusal.FailureCategory: JobFailureCategory.OutOfMemory } => JobFailureCategory.OutOfMemory,
        AssessorUnavailableException { SlotsBusyDetail: not null } => JobFailureCategory.SlotsBusy,
        ProposalRefusalException => JobFailureCategory.Semantic,
        _ => null,
    };

    internal static string? Code(Exception exception) => Category(exception) switch
    {
        _ when exception is AssessorUnavailableException { SlotsBusyDetail: not null } => RefusalCodes.PanGlossSlotsBusy,
        JobFailureCategory.ParserKilled => RefusalCodes.AssessParserKilled,
        JobFailureCategory.OutOfMemory => RefusalCodes.AssessOutOfMemory,
        JobFailureCategory.SlotsBusy => RefusalCodes.PanGlossSlotsBusy,
        _ => null,
    };
}
