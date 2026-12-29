using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Commands;

/// <summary>
/// The one place that turns a composer name recorded in a Proposal's provenance into the CommandCatalog verb a person or
/// agent types. Every path that stages operations records a composer name listed here, so only a Proposal staged before
/// composers were kept reads as <see cref="OperationComposers.Unknown"/>.
/// </summary>
internal static class ComposerVerbNames
{
    private static Dictionary<string, string> Build()
    {
        var map = ProposalCommands.DraftComposers.Values
            .ToDictionary(definition => definition.Composer, definition => definition.Verb, StringComparer.Ordinal);
        map[RecordImportProvenance.ComposerName] = RecordImportVerb;
        foreach (var (composer, verb) in StagingPathVerbs) map[composer] = verb;
        return map;
    }

    /// <summary>
    /// The composer each staging path that is no registered composer records, and the verb it runs under. A path
    /// that stages operations without a name here is refused when it stages (see <c>ComposeStepsIntoDraft</c>).
    /// </summary>
    internal static IReadOnlyDictionary<string, string> StagingPathVerbs { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [AddSetGlossComposer] = "add-set-gloss",
        [AddDeleteLexemeFormComposer] = "add-delete-lexeme-form",
        [PromoteGlossComposer] = "promote-gloss",
        [WordDecisionComposer] = "word-decision import",
        ["AnalysisChange"] = "pending-changes",
        ["AnswerChange"] = "compose-edit-analysis-decision",
        ["ImportLexiconDocument"] = "import lexicon-document",
        ["AddGdrSection"] = "guide add",
        ["MoveGdrSection"] = "guide move",
        ["SetGdrTitle"] = "guide edit",
        ["EnsureStandardStyles"] = "guide edit",
        ["SetTextParagraphs"] = "guide edit",
        ["SetTextRichString"] = "guide edit",
        ["AddGuideSource"] = "guide source add",
        ["LinkGuideSource"] = "guide source link",
        ["AddGuidePattern"] = "guide pattern add",
        ["RetireGuidePattern"] = "guide pattern retire",
        ["ApproveGuidePattern"] = "guide pattern approve",
        ["ReaffirmGuidePatterns"] = "guide reaffirm",
        ["RecordParsimonyDisposition"] = "parsimony dispose",
        ["ReviseParsimonyDisposition"] = "parsimony revise",
        ["RetractParsimonyDisposition"] = "parsimony retract",
        ["RecordReviewedNegative"] = "parsimony negative confirm",
        ["RetractReviewedNegative"] = "parsimony negative retract",
    };

    private static readonly IReadOnlyDictionary<string, string> VerbByProvenance = Build();

    /// <summary>The composer recorded for an operation staged by <c>add-set-gloss</c>.</summary>
    internal const string AddSetGlossComposer = "AddSetGloss";

    /// <summary>The composer recorded for an operation staged by <c>add-delete-lexeme-form</c>.</summary>
    internal const string AddDeleteLexemeFormComposer = "AddDeleteLexemeForm";

    /// <summary>The composer recorded for an operation staged by <c>promote-gloss</c>.</summary>
    internal const string PromoteGlossComposer = "PromoteGloss";
    internal const string WordDecisionComposer = "word-decisions";

    /// <summary>The catalog verb the record import runs under.</summary>
    internal const string RecordImportVerb = "import";

    /// <summary>The verb for a recorded composer name, or null when no single catalog verb made it.</summary>
    internal static string? Of(string provenanceName) => VerbByProvenance.GetValueOrDefault(provenanceName);

    /// <summary>Every verb <c>--composer</c> accepts, sorted, with <see cref="OperationComposers.Unknown"/> last.</summary>
    internal static IReadOnlyList<string> Known { get; } =
        [.. VerbByProvenance.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), OperationComposers.Unknown];

    /// <summary>Whether the catalog holds the verb.</summary>
    internal static bool InCatalog(string verb) => CommandCatalog.All.Any(command => command.Name == verb);
}
