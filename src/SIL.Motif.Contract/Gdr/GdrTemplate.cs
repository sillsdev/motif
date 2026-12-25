namespace SIL.Motif.Contract.Gdr;

/// <summary>The fixed parts of a Grammar Guide section, in template order.</summary>
public static class GdrTemplate
{
    public const string HowItWorks = "How it works";
    public const string Examples = "Examples";
    public const string GroupingCommands = "Grouping commands";
    public const string Exceptions = "Exceptions";
    public const string Decisions = "Decisions";
    public const string OpenQuestions = "Open questions";
    public const string InTheGrammar = "In the grammar";

    /// <summary>
    /// The title of the Frame, which sits after Sounds and spelling: the word classes, slots, classes, phonemes and glosses the grammar
    /// is allowed to use, one bullet per name. It is a part of the Guide, not a heading of a section's template.
    /// </summary>
    public const string FramePartTitle = "Frame";

    /// <summary>The template headings in the order a section lists them.</summary>
    public static IReadOnlyList<string> Headings { get; } =
        [HowItWorks, Examples, GroupingCommands, Exceptions, Decisions, OpenQuestions, InTheGrammar];

    /// <summary>The info string that tags a query definition block.</summary>
    public const string QueryBlockTag = "motif-query";

    /// <summary>The info string that tags a display directive block.</summary>
    public const string ShowBlockTag = "motif-show";

    /// <summary>The info string that tags a claim block.</summary>
    public const string ClaimBlockTag = "motif-claim";
}
