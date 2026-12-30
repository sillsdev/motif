using System;
using System.Collections.Generic;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Rendering;

namespace SIL.Motif.Cli.Rendering;

/// <summary>
/// Single place that turns a typed <see cref="Refusal"/> into a CLI <see cref="CommandResult"/>.
/// Human output uses a uniform 3-line layout (what happened, why, exact next step); <c>--json</c>
/// preserves the structured <see cref="FailureEnvelope"/> unchanged. Corpus refusals omit the
/// terminal <c>error: </c> prefix consistently across all commands.
/// </summary>
internal static class CliRefusalRenderer
{
    private const string NextMarker = "Next:";

    internal static CommandResult Render(Refusal refusal, bool asJson)
    {
        if (asJson)
        {
            var envelope = CliNext.Envelope(
                refusal.Reason, RefusalText.Bound(refusal.Message),
                refusal.Facts.Count > 0 ? RefusalText.Bound(refusal.Facts) : null, refusal.Code,
                refusal.ParserDiagnostic, refusal.Facts.GetValueOrDefault("jobId"));
            return new CommandResult(
                FailureEnvelope.ExitCodeFor(refusal.Reason),
                ProjectionJson.Serialize(envelope) + Environment.NewLine, refusal.Reason);
        }

        // Corpus refusals never carried an "error: " prefix before they were typed; preserved across all commands.
        var prefix = refusal.Code.StartsWith("corpus.", StringComparison.Ordinal) ? "" : "error: ";
        return new CommandResult(
            FailureEnvelope.ExitCodeFor(refusal.Reason),
            FormatThreeLine(prefix, refusal),
            refusal.Reason);
    }

    internal static string FormatThreeLine(string prefix, Refusal refusal)
    {
        var terminalMessage = RefusalText.ForTerminal(refusal.Message, refusal.Code);
        var (what, embeddedNext) = SplitEmbeddedNext(terminalMessage);
        var (why, catalogNext) = CliNext.Explain(refusal);
        var next = embeddedNext ?? catalogNext;
        return prefix + what + Environment.NewLine
            + "Why: " + why + Environment.NewLine
            + "Next: " + next + Environment.NewLine;
    }

    private static (string What, string? EmbeddedNext) SplitEmbeddedNext(string message)
    {
        var index = message.LastIndexOf(NextMarker, StringComparison.Ordinal);
        if (index < 0)
            return (message.TrimEnd(), null);

        var next = message[(index + NextMarker.Length)..].Trim();
        var what = message[..index].TrimEnd();
        if (string.IsNullOrEmpty(what) || string.IsNullOrEmpty(next))
            return (message.TrimEnd(), null);

        return (what, next);
    }
}
