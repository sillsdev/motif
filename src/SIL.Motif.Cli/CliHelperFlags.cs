namespace SIL.Motif.Cli;

/// <summary>
/// The flags the shared argument helpers read, by helper. A verb that calls a helper declares these in its usage lines;
/// the flag-declaration test maps each helper call to its set and checks the helper's own reads stay inside it.
/// </summary>
internal static class CliHelperFlags
{
    /// <summary><c>PagingFlags.Read</c>, <c>TryLimit</c> and <c>Page</c>.</summary>
    internal static readonly string[] Paging = ["limit", "cursor"];

    /// <summary><c>PagingFlags.Paged</c>: the page, and a file of every row.</summary>
    internal static readonly string[] Paged = [.. Paging, "out", "force", "project"];

    /// <summary>The licence capability flags: <c>HasAnyLicenceFlag</c> and <c>CorpusCommands.CapabilitiesFromFlags</c>.</summary>
    internal static readonly string[] Licence =
        ["may-derive", "may-redistribute", "may-use-commercially", "requires-attribution", "licence-basis"];

    /// <summary><c>TryReadCitation</c>.</summary>
    internal static readonly string[] Citation = ["cite-source", "cite-locator"];

    /// <summary><c>TryReadSelectionLimits</c>.</summary>
    internal static readonly string[] SelectionLimits = ["time-mode", "time-limit-ms", "parser-work-limit"];
}
