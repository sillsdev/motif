using SIL.Motif.Contract.Query.Corpus;

namespace SIL.Motif.Cli;

/// <summary>
/// Recognises the retired <c>motif query corpus forms</c> spellings.
/// </summary>
internal static class CorpusQueryCli
{
    /// <summary>True for the retired <c>query corpus forms</c> and <c>query --corpus ... forms</c> spellings.</summary>
    public static bool IsRetired(IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals) =>
        CorpusRunLine.IsRetiredLine(positionals) || (flags.ContainsKey("corpus") && positionals.FirstOrDefault() == "forms");
}
