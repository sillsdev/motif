using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads the parser version for a query; a timeout refuses with its reason.</summary>
internal static class ParserVersionRefusal
{
    /// <summary>The version, or the refusal naming the binary, the wait and the fix; a parser that cannot start is refused by the query itself.</summary>
    internal static (string Version, Refusal? Refusal) Read(string executable, TimeSpan? probeCap = null)
    {
        var check = ParserExecutableIdentity.CheckVersion(executable, probeCap);
        return check.Reason is { } reason
            ? (check.Version, new Refusal(RefusalCodes.WordTraceParserUnavailable, FailureReason.Refused,
                reason + "; the query was not run (start the parser once by hand to warm the machine, then retry)"))
            : (check.Version, null);
    }
}
