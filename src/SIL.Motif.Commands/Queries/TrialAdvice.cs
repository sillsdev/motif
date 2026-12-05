namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The words every "no Trial" refusal ends with: the command that records one, filled from the call. CLI and MCP get the
/// same text because it is built here, before either renders it.
/// </summary>
public static class TrialAdvice
{
    /// <summary>The command that records a Trial for <paramref name="proposalId"/> and waits for its report.</summary>
    public static string Command(string? fwDataPath, string proposalId) =>
        "motif trial --project " + ProjectArg(fwDataPath) + " " + proposalId + " --wait";

    /// <summary><paramref name="lead"/>, then the command that records the Trial.</summary>
    /// <param name="lead">What the verb could not do, as a sentence that does not name the command.</param>
    /// <param name="fwDataPath">The project, or null to show a placeholder.</param>
    /// <param name="proposalId">The Proposal to try.</param>
    public static string Missing(string lead, string? fwDataPath, string proposalId) =>
        lead + " Run: " + Command(fwDataPath, proposalId);

    /// <summary>The message of a <c>trial.none</c> refusal.</summary>
    public static string None(string? fwDataPath, string proposalId) =>
        Missing("No Trial is recorded for this Proposal.", fwDataPath, proposalId);

    /// <summary>The project argument of a suggested command: the path quoted when it needs it, else a placeholder.</summary>
    public static string ProjectArg(string? fwDataPath) =>
        string.IsNullOrWhiteSpace(fwDataPath) ? "<fwdata>" :
        fwDataPath.Any(char.IsWhiteSpace) ? "\"" + fwDataPath + "\"" : fwDataPath;
}
