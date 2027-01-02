using System.Reflection;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

/// <summary>
/// The closed registry of refusal codes: one <see cref="RefusalSpec"/> per constant of
/// <see cref="RefusalCodes"/>, <see cref="HostRefusalCodes"/> and <see cref="ParsimonyRefusalCodes"/>, keyed by
/// code. A front end renders a refusal's next step from its spec, so no front end keeps a table of advice.
/// </summary>
/// <remarks>
/// Pinned by `EveryRegisteredCodeHasASpec`: a constant without a spec, or a spec without a constant, fails the
/// suite. A spec's reason is the one most of the code's call sites use; the refusal itself carries the reason
/// that applied. Each area's constants and `Specs&lt;Area&gt;()` method live together in
/// `Refusals/Refusals.&lt;Area&gt;.cs` (with `Host` in `Refusals/Refusals.Host.cs` and `Parsimony` in
/// `Refusals/Refusals.Parsimony.cs`).
/// </remarks>
public static partial class RefusalCatalog
{
    /// <summary>Every registered refusal code mapped to its spec.</summary>
    public static IReadOnlyDictionary<string, RefusalSpec> Specs { get; } = Build();

    private static IReadOnlyDictionary<string, RefusalSpec> Build()
    {
        var specs = new Dictionary<string, RefusalSpec>(StringComparer.Ordinal);
        foreach (var spec in Areas<RefusalSpec>("Specs"))
            specs.Add(spec.Code, spec);
        return specs;
    }

    // Area files supply Specs<Area>(); a new area then edits no shared list.
    private static IEnumerable<T> Areas<T>(string prefix) =>
        typeof(RefusalCatalog).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => method.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                method.GetParameters().Length == 0 && method.ReturnType == typeof(IEnumerable<T>))
            .OrderBy(method => method.Name, StringComparer.Ordinal)
            .SelectMany(method => (IEnumerable<T>)method.Invoke(null, null)!);

    /// <summary>Selects outcome-specific Help for a wait that stopped or could not confirm cleanup.</summary>
    public static string? WaitOutcomeHelp(Refusal refusal)
    {
        if (refusal.Code == RefusalCodes.JobWaitFailed) return "job-wait-failed";
        if (refusal.Code is not (RefusalCodes.JobWaitTimeout or RefusalCodes.JobWaitCancelled or
            RefusalCodes.JobWaitCleanupUnconfirmed)) return null;
        var status = refusal.Facts.GetValueOrDefault("jobStatus") ?? refusal.Facts.GetValueOrDefault("status");
        if (refusal.Facts.GetValueOrDefault("cleanup") == "incomplete")
            return refusal.Facts.GetValueOrDefault("terminal") == "true" ? "job-wait-cleanup" : "job-wait-unconfirmed";
        if (status == "cancelled" || refusal.Facts.GetValueOrDefault("jobCancelled") == "true")
            return "job-wait-ended-cancelled";
        return refusal.Facts.GetValueOrDefault("terminal") == "true" ? "job-wait-ended" : null;
    }

    /// <summary>Selects outcome-specific Help when one refusal code covers different saved/unsaved or job states.</summary>
    public static string? OutcomeHelp(Refusal refusal)
    {
        if (refusal.Code is RefusalCodes.DraftOutOfMemory or RefusalCodes.DraftInvalid &&
            refusal.Facts.GetValueOrDefault("saved") == "true")
            return "draft-saved-follow-up-failed";
        if (refusal.Code == RefusalCodes.DraftOutOfMemory)
            return "draft.out-of-memory";
        return WaitOutcomeHelp(refusal);
    }

    /// <summary>The next step for a refusal with its facts; a job-starting wait that timed out leaving the job running advises <c>jobs wait</c> instead of repeating.</summary>
    public static NextStep? NextStepFor(Refusal refusal)
    {
        if (refusal.Code == RefusalCodes.JobWaitTimeout &&
            refusal.Facts.GetValueOrDefault("startsJob") == "true" &&
            refusal.Facts.ContainsKey("jobId"))
            return Command("jobs wait", ("job_id", NextArg.Fact("jobId")), Caller("project"));
        if (refusal.Code is RefusalCodes.DraftOutOfMemory or RefusalCodes.DraftInvalid &&
            refusal.Facts.GetValueOrDefault("saved") == "true" &&
            refusal.Facts.ContainsKey("draftName"))
            return Command("show", Caller("project"), ("proposal", NextArg.Fact("draftName")));
        return Specs.GetValueOrDefault(refusal.Code)?.StepFor(refusal.Facts);
    }

    private static readonly IReadOnlyDictionary<FailureReason, string> ReasonHints = new Dictionary<FailureReason, string>
    {
        [FailureReason.InvalidArgument] = "Fix the argument the message names and try again.",
        [FailureReason.NotFound] = "Check the id or name against what the read commands return, then try again.",
        [FailureReason.Refused] = "Do not repeat this request unchanged. Read the message and change what it names.",
        [FailureReason.Cancelled] = "The work was cancelled. Try again if it is still wanted.",
        [FailureReason.StoppedByBudget] = "The run reached its time limit. Narrow the selection or raise the limit, then try again.",
        [FailureReason.Busy] = "Motif is busy. Wait a few seconds and repeat the same request.",
        [FailureReason.StoreInconsistent] = "Motif's stored data for this project is damaged. Stop and tell the linguist.",
        [FailureReason.InternalError] = "This is a Motif fault. Do not repeat this request unchanged; " +
            "report the message to the Motif developers.",
    };

    /// <summary>The steering sentence a failure of this reason gets when its code has no Help of its own; shared by every surface.</summary>
    public static string ReasonHint(FailureReason reason) =>
        ReasonHints.GetValueOrDefault(reason) ?? ReasonHints[FailureReason.StoreInconsistent];

    private static RefusalSpec Spec(string code, FailureReason reason, NextStep? next = null) =>
        new(code, reason, next);

    private static NextStep Command(string command, params (string Name, NextArg Arg)[] args) =>
        new(command, args.ToDictionary(arg => arg.Name, arg => arg.Arg, StringComparer.Ordinal));

    private static (string Name, NextArg Arg) Caller(string name) => (name, NextArg.Caller(name));
}
