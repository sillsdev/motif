using System;
using System.Collections.Generic;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Rendering;

namespace SIL.Motif.Cli.Rendering;

/// <summary>
/// Single place that turns a typed <see cref="Refusal"/> into a CLI <see cref="CommandResult"/>.
/// Corpus refusals omit the terminal <c>error: </c> prefix consistently across all commands,
/// including <c>promote-gloss</c> and other Proposal commands.
/// </summary>
internal static class CliRefusalRenderer
{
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
            prefix + RefusalText.ForTerminal(refusal.Message, refusal.Code) + Environment.NewLine,
            refusal.Reason);
    }
}
