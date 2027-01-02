using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The project's Source list has no Source with that id.</summary>
    public const string SourceNotFound = "source.not-found";
    /// <summary>A Source read named no id.</summary>
    public const string SourceIdInvalid = "source.id-invalid";
    /// <summary>A chapter reference is not a book and a chapter number, such as MAT 5.</summary>
    public const string SourceRefInvalid = "source.ref-invalid";
    /// <summary>The folder named for a Source does not exist on this machine.</summary>
    public const string SourceFolderMissing = "source.folder-missing";
    /// <summary>The Source's opened Paratext text has no such chapter, so it cannot be made Current.</summary>
    public const string SourceChapterNotInSource = "source.chapter-not-in-source";
    /// <summary>The id of a new Source is already used by a Source in the list or staged in the pending changes.</summary>
    public const string SourceIdInUse = "source.id-in-use";
    /// <summary>The id of a new Source belongs to a removed Source; restore that Source instead.</summary>
    public const string SourceIdRemoved = "source.id-removed";
    /// <summary>The Context text does not parse in the Source's versification.</summary>
    public const string SourceContextInvalid = "source.context-invalid";
    /// <summary>The versification is not one of the built-in names.</summary>
    public const string SourceVersificationUnknown = "source.versification-unknown";
    /// <summary>A Source that is not Paratext names no path to its material.</summary>
    public const string SourcePathMissing = "source.path-missing";
    /// <summary>A Source path escapes the project's corpora folder or cannot be used on this system.</summary>
    public const string SourcePathInvalid = "source.path-invalid";
    /// <summary>The filter of a Source is not a query expression.</summary>
    public const string SourceFilterNotApplied = "source.filter-not-applied";
    /// <summary>A Source's file or folder is not on this machine, so no verb can read it. Facts: sourceId, path, machineLocal.</summary>
    public const string SourceFileMissing = "source.file-missing";
    /// <summary>A verb that reads a corpus was given none and the project has no corpus or word-list Source.</summary>
    public const string CorpusNoSource = "corpus.no-source";
    /// <summary>The Source kind is not one of paratext, corpus, word-list or non-word.</summary>
    public const string SourceKindUnsupported = "source.kind-unsupported";
    /// <summary>A bundle was given for a corpus id the project's store already holds; the bundle would be ignored.</summary>
    public const string SourceBundleOnExisting = "source.bundle-on-existing";
    /// <summary>The Source's text has no word at this location, so there is no Occurrence to approve or clear.</summary>
    public const string SourceOccurrenceNotFound = "source.occurrence-not-found";
    /// <summary>The word at this location has no letter, so it is not an Occurrence that can be approved.</summary>
    public const string SourceOccurrenceNotEligible = "source.occurrence-not-eligible";
    /// <summary>The analysis chosen belongs to a different wordform than the word at this location.</summary>
    public const string SourceAnalysisMismatch = "source.analysis-mismatch";
    /// <summary>Approving needs a stored analysis, or a parser reading with its wordform, and the request gave neither or both.</summary>
    public const string SourceAnalysisNeeded = "source.analysis-needed";
    /// <summary>The wordform for a parser reading is not in the project, so its analysis cannot be added.</summary>
    public const string SourceWordformMissing = "source.wordform-missing";
    /// <summary>An AI named the reserved pending-changes Draft for a Source edit; it must use a named Proposal.</summary>
    public const string SourceAiNeedsProposal = "source.ai-needs-proposal";
    /// <summary>The Source has no derived word-place index.</summary>
    public const string SourceIndexMissing = "source.index-missing";
    /// <summary>The Source index is stale or has a refresh pending.</summary>
    public const string SourceIndexStale = "source.index-stale";
    /// <summary>The indexed generation changed since the continuation was issued.</summary>
    public const string SourceGenerationChanged = "source.generation-changed";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsSource() =>
    [
        Spec(RefusalCodes.SourceIndexMissing, FailureReason.NotFound),
        Spec(RefusalCodes.SourceIndexStale, FailureReason.Refused),
        Spec(RefusalCodes.SourceGenerationChanged, FailureReason.Refused),
        Spec(RefusalCodes.SourceIdInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.SourceRefInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceFolderMissing, FailureReason.NotFound),
        Spec(RefusalCodes.SourceChapterNotInSource, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceIdInUse, FailureReason.Refused),
        Spec(RefusalCodes.SourceIdRemoved, FailureReason.Refused),
        Spec(RefusalCodes.SourceContextInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceVersificationUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceKindUnsupported, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceBundleOnExisting, FailureReason.Refused),
        Spec(RefusalCodes.SourcePathMissing, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourcePathInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceFilterNotApplied, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceFileMissing, FailureReason.NotFound, NextStep.PersonStep()),
        Spec(RefusalCodes.CorpusNoSource, FailureReason.InvalidArgument, Command("source add", Caller("project"))),
        Spec(RefusalCodes.SourceOccurrenceNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.SourceOccurrenceNotEligible, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceAnalysisMismatch, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceAnalysisNeeded, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SourceWordformMissing, FailureReason.NotFound),
        Spec(RefusalCodes.SourceAiNeedsProposal, FailureReason.Refused),
    ];
}
