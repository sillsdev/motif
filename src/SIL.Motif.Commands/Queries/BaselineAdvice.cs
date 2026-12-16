namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The words every "no Baseline yet" refusal ends with: the command that captures one. CLI and MCP get the same text
/// because it is built here, before either renders it.
/// </summary>
public static class BaselineAdvice
{
    /// <summary>The command that captures a Baseline.</summary>
    public const string CaptureCommand = "motif baseline capture --project <fwdata>";

    /// <summary><paramref name="lead"/>, then the capture command.</summary>
    /// <param name="lead">What the verb could not do, as a sentence that does not name the command.</param>
    /// <param name="_">The project; the advice is the same for every project.</param>
    public static string Missing(string lead, string _) => lead + " Run: " + CaptureCommand;
}
