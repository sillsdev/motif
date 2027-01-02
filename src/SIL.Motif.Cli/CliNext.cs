using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Help;

namespace SIL.Motif.Cli;

/// <summary>
/// The <c>next</c> steering sentence of a CLI failure envelope: what MCP's <c>Next:</c> line says, with a next
/// command written as a <c>motif</c> line the caller can run.
/// </summary>
internal static class CliNext
{
    /// <summary>The one Help catalogue the CLI process reads; `help` uses it too, so Help loads once.</summary>
    internal static readonly HelpCatalog Help = HelpCatalog.Load();

    /// <summary>The steering sentence for a failure, from its code's Help and next step when it has them.</summary>
    public static string For(FailureReason reason, string? code = null, string? message = null,
        IReadOnlyDictionary<string, string>? facts = null)
    {
        var fallback = RefusalCatalog.ReasonHint(reason);
        if (code is null) return fallback;
        var refusal = new Refusal(code, reason, string.IsNullOrWhiteSpace(message) ? code : message, facts);
        var outcomeHelp = RefusalCatalog.OutcomeHelp(refusal);
        var hint = outcomeHelp is not null ? Help.RefusalWhy(outcomeHelp) ?? fallback :
            RefusalCatalog.NextStepFor(refusal) is { } step && Help.RefusalWhy(code) is { } why
                ? why + RenderStep(step, refusal)
                : fallback;
        if (outcomeHelp == "draft-saved-follow-up-failed" && RefusalCatalog.NextStepFor(refusal) is { } savedStep)
            hint += RenderStep(savedStep, refusal);
        foreach (var (key, value) in refusal.Facts) hint = hint.Replace("{" + key + "}", value, StringComparison.Ordinal);
        return hint;
    }

    /// <summary>Splits refusal guidance into separate <c>Why</c> and <c>Next</c> lines for human terminal output.</summary>
    internal static (string Why, string Next) Explain(Refusal refusal)
    {
        var fallbackNext = RefusalCatalog.ReasonHint(refusal.Reason);
        var outcomeHelp = RefusalCatalog.OutcomeHelp(refusal);
        var helpKey = outcomeHelp ?? refusal.Code;
        var why = Help.RefusalWhy(helpKey) ?? ReasonWhy(refusal.Reason);
        string next;
        if (refusal.Code == RefusalCodes.StoreRestorePointMissing)
        {
            next = "Apply writes a restore point each time it changes the project; restore a `motif store backup` with `motif store restore` instead.";
        }
        else if (RefusalCatalog.NextStepFor(refusal) is { } step)
        {
            next = step.Command == NextStep.AskPerson
                ? "Ask the person to run this command (without --autonomous)."
                : RenderStep(step, refusal).Trim() is { Length: > 0 } rendered
                    ? rendered
                    : fallbackNext;
        }
        else if (refusal.Code == RefusalCodes.DraftOutOfMemory)
        {
            next = "Compose a smaller batch, or set MOTIF_MEMORY_BUDGET to a larger size such as 4G before trying again.";
        }
        else
        {
            next = fallbackNext;
        }

        foreach (var (key, value) in refusal.Facts)
        {
            why = why.Replace("{" + key + "}", value, StringComparison.Ordinal);
            next = next.Replace("{" + key + "}", value, StringComparison.Ordinal);
        }

        return (why, next);
    }

    private static string ReasonWhy(FailureReason reason) => reason switch
    {
        FailureReason.InvalidArgument => "The command arguments or values were not valid.",
        FailureReason.NotFound => "The requested item could not be found.",
        FailureReason.Refused => "Motif refused to perform this action to keep the project safe.",
        FailureReason.Cancelled => "The operation was stopped before it finished.",
        FailureReason.StoppedByBudget => "The operation hit its configured time limit.",
        FailureReason.Busy => "Another Motif process or FieldWorks is currently using the project.",
        FailureReason.StoreInconsistent => "Motif's stored data for this project could not be verified.",
        FailureReason.InternalError => "An unexpected internal error occurred inside Motif.",
        _ => "The command could not complete as requested.",
    };

    /// <summary>A failure envelope carrying the steering sentence its reason and code earn.</summary>
    public static FailureEnvelope Envelope(FailureReason reason, string message,
        IReadOnlyDictionary<string, string>? detail = null, string? code = null,
        ParserCompileDiagnostic? parserDiagnostic = null, string? jobId = null) =>
        new(reason, message, detail, code, parserDiagnostic, For(reason, code, message, detail), jobId);

    // The one argument a verb takes by position on the command line, named by its wire name.
    private static string? PositionalArgument(string command) => CommandCatalog.Find(command)?.Cli?.PositionalArgument;

    private static string RenderStep(NextStep step, Refusal refusal)
    {
        if (step.Command == NextStep.AskPerson) return string.Empty;
        var empty = new Dictionary<string, string>();
        var values = step.Args.Select(pair => (pair.Key, Value: pair.Value.Resolve(refusal.Facts, empty))).ToList();
        if (step.Command == NextStep.RepeatCall)
        {
            var given = values.Where(pair => pair.Value is not null).Select(pair => pair.Key + " set to " + pair.Value).ToList();
            return " Repeat this command" + (given.Count == 0 ? "" : " with " + string.Join(" and ", given)) + ".";
        }
        var verb = step.Command == "query subject" ? "query" : step.Command;
        var positional = step.Command == "query subject" ? "from" : PositionalArgument(step.Command);
        var flags = string.Concat(values.Select(pair => pair.Key == positional
            ? " " + (pair.Value ?? "<" + pair.Key + ">")
            : " --" + pair.Key.Replace('_', '-') + " " + (pair.Value ?? "<" + pair.Key + ">")));
        flags += CommandCatalog.Find(step.Command)?.Cli?.OpenChoices(values.Select(pair => pair.Key).ToArray());
        // Only a person may run a HumanOnly command, so MCP and the CLI both tell the caller to ask.
        var humanOnly = CommandCatalog.Find(step.Command)?.Agent == AgentClass.HumanOnly;
        return (humanOnly ? " Ask the person to run `motif " : " Run `motif ") + verb + flags + "`.";
    }
}
