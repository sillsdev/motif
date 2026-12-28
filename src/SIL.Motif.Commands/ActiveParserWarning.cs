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
            $"this grammar with HermitCrab. To switch, run `motif new --project \"{fwDataPath}\" --draft use-hc --label \"Use HermitCrab\"`, " +
            $"then `motif compose-set-active-parser --project \"{fwDataPath}\" --draft use-hc " +
            "--intent '{\"activeParser\":\"HC\"}'`, then `proposal rationale`, " +
            "`proposal black --not-applicable guide`, `finalize`, `dry-run --wait` and `apply --proposal` (no Trial is " +
            "needed), and capture a new Baseline. `motif help compose-set-active-parser` lists every command.",
    };
}
