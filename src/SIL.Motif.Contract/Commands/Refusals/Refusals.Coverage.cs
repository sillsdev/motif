using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The coverage answer is larger than a reply may be; a smaller <c>--limit</c> or a file with <c>--out</c> reads it.</summary>
    public const string CoverageOverBudget = "coverage.over-budget";
    /// <summary>A coverage request names no ledger, sidecar or frequency file, or gives a limit or frequency format outside its range.</summary>
    public const string CoverageInvalidRequest = "coverage.invalid-request";
    /// <summary>A named ledger, sidecar, frequency, audit or protected-set path cannot be read.</summary>
    public const string CoverageFileUnreadable = "coverage.file-unreadable";
    public const string CoverageNotUtf8 = "coverage.not-utf8";
    public const string CoverageEmptyFile = "coverage.empty-file";
    public const string CoverageBadHeader = "coverage.bad-header";
    public const string CoverageWrongFieldCount = "coverage.wrong-field-count";
    public const string CoverageEmptyWord = "coverage.empty-word";
    public const string CoverageEmptyGrammarRevision = "coverage.empty-grammar-revision";
    public const string CoverageBadTokens = "coverage.bad-tokens";
    public const string CoverageBadState = "coverage.bad-state";
    public const string CoverageBadExpectedReadings = "coverage.bad-expected-readings";
    public const string CoverageRowCountMismatch = "coverage.row-count-mismatch";
    public const string CoverageTokenSumMismatch = "coverage.token-sum-mismatch";
    public const string CoverageDigestMismatch = "coverage.digest-mismatch";
    public const string CoverageSidecarMissing = "coverage.sidecar-missing";
    public const string CoverageSidecarInvalidJson = "coverage.sidecar-invalid-json";
    public const string CoverageSidecarDuplicateKey = "coverage.sidecar-duplicate-key";
    public const string CoverageSidecarMissingKey = "coverage.sidecar-missing-key";
    public const string CoverageSidecarInvalidValue = "coverage.sidecar-invalid-value";
    public const string CoverageFrequencyMalformed = "coverage.frequency-malformed";
    /// <summary>The project has no Active corpus or word-list Source, or its Sources hold no word, so there is nothing to parse and no state can be measured.</summary>
    public const string CoverageNoCorpusSource = "coverage.no-corpus-source";
    /// <summary>The live grammar's parse could not be built or loaded (PanGloss missing or failing, the project unreadable), so no state can be measured.</summary>
    public const string CoverageParseUnavailable = "coverage.parse-unavailable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCoverage() =>
    [
        Spec(RefusalCodes.CoverageOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.CoverageInvalidRequest, FailureReason.InvalidArgument),
        Spec(RefusalCodes.CoverageFileUnreadable, FailureReason.NotFound),
        Spec(RefusalCodes.CoverageNotUtf8, FailureReason.Refused),
        Spec(RefusalCodes.CoverageEmptyFile, FailureReason.Refused),
        Spec(RefusalCodes.CoverageBadHeader, FailureReason.Refused),
        Spec(RefusalCodes.CoverageWrongFieldCount, FailureReason.Refused),
        Spec(RefusalCodes.CoverageEmptyWord, FailureReason.Refused),
        Spec(RefusalCodes.CoverageEmptyGrammarRevision, FailureReason.Refused),
        Spec(RefusalCodes.CoverageBadTokens, FailureReason.Refused),
        Spec(RefusalCodes.CoverageBadState, FailureReason.Refused),
        Spec(RefusalCodes.CoverageBadExpectedReadings, FailureReason.Refused),
        Spec(RefusalCodes.CoverageRowCountMismatch, FailureReason.Refused),
        Spec(RefusalCodes.CoverageTokenSumMismatch, FailureReason.Refused),
        Spec(RefusalCodes.CoverageDigestMismatch, FailureReason.Refused),
        Spec(RefusalCodes.CoverageSidecarMissing, FailureReason.Refused),
        Spec(RefusalCodes.CoverageSidecarInvalidJson, FailureReason.Refused),
        Spec(RefusalCodes.CoverageSidecarDuplicateKey, FailureReason.Refused),
        Spec(RefusalCodes.CoverageSidecarMissingKey, FailureReason.Refused),
        Spec(RefusalCodes.CoverageSidecarInvalidValue, FailureReason.Refused),
        Spec(RefusalCodes.CoverageFrequencyMalformed, FailureReason.Refused),
        Spec(RefusalCodes.CoverageNoCorpusSource, FailureReason.InvalidArgument, Command("source add", Caller("project"))),
        Spec(RefusalCodes.CoverageParseUnavailable, FailureReason.Refused, NextStep.PersonStep()),
    ];
}
