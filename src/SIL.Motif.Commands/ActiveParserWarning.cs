using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>The one line that says a project is not set to HermitCrab, and how to switch it.</summary>
internal static class ActiveParserWarning
{
    /// <summary>Null when the parser is HC or was not recorded.</summary>
    internal static string? For(string? activeParser, string fwDataPath) => activeParser switch
    {
        null or ActiveParserParameters.HermitCrab => null,
        ProjectSummarySnapshot.UnreadableParser =>
            "The project's ParserParameters cannot be read as XML, so Motif cannot tell or set which parser " +
            "FieldWorks runs. Fix it in FieldWorks.",
        _ => $"The project's active parser is {activeParser}, not HC (HermitCrab), so FieldWorks does not parse " +
            "this grammar with HermitCrab. To switch, run " + Steps(fwDataPath) + ". `motif new` prints the " +
            $"<proposalId> and `motif guide list --project \"{fwDataPath}\"` the <section-id>s. No Trial is needed. " +
            "With a Baseline, this warning goes away at the next Baseline capture.",
    };

    // An agent is refused without --guide and --message, so both are printed; a person may leave them out.
    private static string Steps(string fwDataPath)
    {
        var project = $"--project \"{fwDataPath}\"";
        string[] commands =
        [
            $"motif new {project} --draft use-hc --label \"Use HermitCrab\"",
            $"motif compose-set-active-parser {project} --draft use-hc --intent '{{\"activeParser\":\"HC\"}}' " +
                "--guide <section-id>",
            $"motif proposal rationale <proposalId> {project} --text \"FieldWorks should parse with HermitCrab.\"",
            $"motif proposal black use-hc {project} --not-applicable guide --reason \"Only selects the HermitCrab parser\"",
            $"motif finalize {project} --draft use-hc",
            $"motif dry-run {project} <proposalId> --wait",
            $"motif apply --proposal <proposalId> {project} --message \"Use HermitCrab\"",
            $"motif baseline capture {project}",
        ];
        return string.Join(", then ", commands.Select(command => $"`{command}`"));
    }
}
