using System.Globalization;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The words every "no Baseline yet" refusal ends with: the command that captures one and, when a store upgrade dropped
/// the Baseline, which upgrade did. CLI and MCP get the same text because it is built here, before either renders it.
/// </summary>
public static class BaselineAdvice
{
    /// <summary>The command that captures a Baseline.</summary>
    public const string CaptureCommand = DroppedResults.BaselineCaptureCommand;

    /// <summary>
    /// <paramref name="lead"/>, then the upgrade that dropped the Baseline if one did, then the capture command.
    /// </summary>
    /// <param name="lead">What the verb could not do, as a sentence that does not name the command.</param>
    /// <param name="fwDataPath">The project, whose paired store's upgrade report says whether an upgrade dropped the Baseline.</param>
    public static string Missing(string lead, string fwDataPath) =>
        string.IsNullOrWhiteSpace(fwDataPath) ? lead + " Run: " + CaptureCommand : FromStore(lead, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fwDataPath))!,
            Path.GetFileNameWithoutExtension(fwDataPath) + ".motif.db"));

    /// <summary>As <see cref="Missing"/>, for a store whose path is already known.</summary>
    public static string FromStore(string lead, string storePath)
    {
        var upgrade = DroppedResults.BaselineDroppedOn(storePath) is { } when
            ? " The store upgrade on " + when.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
              " dropped the Baseline."
            : "";
        return lead + upgrade + " Run: " + CaptureCommand;
    }
}
