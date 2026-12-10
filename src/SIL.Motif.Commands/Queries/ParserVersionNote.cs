using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>A query that only labels its answer with the parser version still runs when the probe timed out, and says so.</summary>
internal static class ParserVersionNote
{
    /// <summary>The version label, and the warning to carry in the answer when a timeout left it unknown.</summary>
    internal static (string Version, string? Warning) Read(string executable)
    {
        var check = ParserExecutableIdentity.CheckVersion(executable);
        return (check.Version, check.Reason is { } reason
            ? reason + "; the version is labelled \"unavailable\" in this answer (start the parser once by hand to warm the machine, then retry)"
            : null);
    }
}
