using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Cli;

/// <summary>The answer to a word after <c>proposal</c> that is not a proposal verb.</summary>
internal static class ProposalVerbs
{
    /// <summary>The refusal for <paramref name="words"/>, the words after <c>proposal</c>, or null when the first is a verb.</summary>
    internal static string? Refusal(IReadOnlyList<string> words, CommandSurfacePolicy policy)
    {
        var verbs = HelpCommand.VisibleVerbs("proposal", policy).Select(name => name["proposal ".Length..]).ToArray();
        var word = words.Count > 0 ? words[0] : null;
        if (word is not null && HelpCommand.VerbGroups["proposal"].Any(name => name.Split(' ')[1] == word)) return null;
        var refused = word is null ? "'proposal' needs a verb." : $"No command 'proposal {word}'.";
        return word switch
        {
            "show" => $"{refused} Did you mean: motif show {(words.Count > 1 ? words[1] : "<proposalId>")} --project <fwdata>?",
            "list" => $"{refused} Did you mean: motif proposals --project <fwdata>?",
            _ => $"{refused} The proposal verbs are: {string.Join(", ", verbs)}.",
        };
    }
}
