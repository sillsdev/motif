using System.Collections.Immutable;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Versions of the PanGloss wire formats pinned by Motif.</summary>
public static class PanGlossInterfaceVersions
{
    /// <summary>The PanGloss source tag that defines the formats Motif reads.</summary>
    public const string SourceTag = "v0.51.0";
    /// <summary>The oldest PanGloss Motif runs <c>batch</c> on: the first that takes <c>--max-words</c>, which every batch names.</summary>
    public const string OldestBatchVersion = "0.50.0";

    /// <summary>Why <c>batch</c> is refused on a parser of <paramref name="version"/>, or null when it is new enough or the version could not be read.</summary>
    internal static string? BatchVersionRefusal(string version) =>
        Version.TryParse(version.Split('-', '+')[0], out var read) && read < Version.Parse(OldestBatchVersion)
            ? $"needs-pangloss-v{OldestBatchVersion}: PanGloss {version} takes no --max-words on batch. " +
              $"Use the PanGloss release Motif pins (v{OldestBatchVersion} or later)."
            : null;

    /// <summary>Why a batch that left words unparsed is refused: Motif always asks for <c>--max-words all</c>.</summary>
    internal static string BatchNotParsedRefusal(int unparsedCount, string? parserVersion)
    {
        var version = string.IsNullOrWhiteSpace(parserVersion) ? "unknown" : parserVersion;
        var words = unparsedCount == 1 ? "1 word" : $"{unparsedCount} words";
        return $"pangloss-ignored-max-words: PanGloss {version} left {words} unparsed (NOTPARSED) even though Motif passed --max-words all.";
    }

    /// <summary>The schema id of the object returned by <c>pangloss --describe</c>.</summary>
    public const string DescribeSchemaId = "pangloss.describe";
    /// <summary>The version of the object returned by <c>pangloss --describe</c>.</summary>
    public const int DescribeSchemaVersion = 2;
    /// <summary>The schema id of reports returned by <c>pangloss grammar-health</c>.</summary>
    public const string GrammarHealthSchemaId = "pangloss.grammar-health";
    /// <summary>The version of reports returned by <c>pangloss grammar-health</c>.</summary>
    public const int GrammarHealthSchemaVersion = 6;
    /// <summary>The identifier of detailed parse-trace documents.</summary>
    public const string TraceDetailsSchemaId = "pangloss.trace-details";
    /// <summary>The version of detailed parse-trace documents.</summary>
    public const int TraceDetailsSchemaVersion = 7;
    /// <summary>The identifier advertised for bounded rejection diagnostics.</summary>
    public const string RejectionTraceSchemaId = "pangloss.diagnostic";
    /// <summary>The version of bounded rejection diagnostics.</summary>
    public const int RejectionTraceSchemaVersion = 3;
    /// <summary>The identifier a PanGloss declares at <c>interfaces.whyNot</c> and writes in every why-not report.</summary>
    public const string WhyNotSchemaId = "pangloss.whynot";
    /// <summary>The version of every why-not report.</summary>
    public const int WhyNotSchemaVersion = 2;
    /// <summary>The id promise a why-not capability must make: every id in a report is a <c>grammar.xml</c> id.</summary>
    public const string WhyNotIds = "grammar-xml";
    /// <summary>What a PanGloss must declare to generate forms with a rule trace, written for the refusal that names it.</summary>
    public const string ServeGenerateNeeded =
        "a PanGloss release after 0.27.0 whose --describe declares interfaces.serveOps.generate (sillsdev/PanGloss#434)";
    /// <summary>What a PanGloss must declare to match phonological patterns over a word list, written for the refusal that names it.</summary>
    public const string ServeMatchNeeded =
        "a PanGloss release after 0.28.1 whose --describe declares interfaces.serveOps.match (sillsdev/PanGloss#436, release v0.29.0)";
    /// <summary>What a PanGloss must declare to match environments, feature bundles and alpha variables, written for the refusal that names it.</summary>
    public const string ServeMatchConstructsNeeded =
        "a PanGloss release whose --describe lists environment, featureBundle and alphaVariable under interfaces.serveOps.match constructs.supported (release v0.30.0)";
    /// <summary>What a PanGloss must declare to match under a chosen segment test, written for the refusal that names it.</summary>
    public const string ServeMatchSegmentTestNeeded =
        "a PanGloss release whose --describe lists engine and identity under interfaces.serveOps.match segmentTests (release v0.31.0)";
    /// <summary>What a PanGloss must declare to list a grammar's natural classes and features over <c>serve</c>, written for the refusal that names it.</summary>
    public const string ServeInventoryNeeded =
        "a PanGloss release whose --describe declares interfaces.serveOps.inventory (release v0.30.0)";
    /// <summary>What a PanGloss must declare to say which phonological rules may change a morpheme over <c>serve</c>, written for the refusal that names it.</summary>
    public const string ServeEffectsNeeded =
        "a PanGloss release whose --describe declares interfaces.serveOps.effects (release v0.31.0)";
    /// <summary>The capture modes the pinned release advertises for bounded rejection diagnostics.</summary>
    public static ImmutableArray<string> RejectionTraceModes { get; } = ["lineage"];
    /// <summary>The meaning of the statistics cache counters.</summary>
    public const int StatsCounterSemanticsVersion = 8;
    /// <summary>
    /// The rule <c>pangloss import --digest</c> says its grammar digest follows; a release with another rule needs Motif's memo keys to change.
    /// </summary>
    public const string GrammarDigestSemantics = "snapshot-grammar-sha256-v1";
    /// <summary>The schema id of the grammar snapshot <c>pangloss import</c> writes.</summary>
    public const string SnapshotSchemaId = "pangloss.snapshot";
    /// <summary>The schema id of structured parser compile errors.</summary>
    public const string CompileErrorSchemaId = "pangloss.compile-error";
    /// <summary>The version of structured parser compile errors.</summary>
    public const int CompileErrorSchemaVersion = 2;
    /// <summary>The schema id of the document a failing command prints on standard output under <c>--json</c>.</summary>
    public const string ErrorSchemaId = "pangloss.error";
    /// <summary>The version of <c>pangloss.error</c> documents.</summary>
    public const int ErrorSchemaVersion = 1;
    /// <summary>The schema id of <c>serve</c>'s ready line, which <c>--describe</c> declares at <c>interfaces.serve</c>.</summary>
    public const string ServeSchemaId = "pangloss.serve";
    /// <summary>The version of <c>serve</c>'s ready line and protocol.</summary>
    public const int ServeSchemaVersion = 4;
    /// <summary>The schema id of the batch TSV, which <c>--describe</c> declares at <c>interfaces.batchTsv</c>.</summary>
    public const string BatchTsvSchemaId = "pangloss.batch-tsv";
    /// <summary>The schema id of <c>batch --analyses</c> rows.</summary>
    public const string ParseAnalysisSchemaId = "pangloss.parse-analysis";
    /// <summary>The version of <c>batch --analyses</c> rows.</summary>
    public const int ParseAnalysisSchemaVersion = 1;
    /// <summary>The schema id of the document <c>facts --json</c> prints.</summary>
    public const string FactsResultSchemaId = "pangloss.facts-result";
    /// <summary>The version of the document <c>facts --json</c> prints.</summary>
    public const int FactsResultSchemaVersion = 1;
    /// <summary>The schema id of the grammar facts context a caller writes for <c>--facts-context</c> and <c>facts --context</c>.</summary>
    public const string FactsContextSchemaId = "pangloss.facts-context";
    /// <summary>The schema id of the phonology-examples result.</summary>
    public const string PhonologyExamplesSchemaId = "pangloss.phonology-examples";
    /// <summary>The version of the phonology-examples result.</summary>
    public const int PhonologyExamplesSchemaVersion = 3;
    /// <summary>The <c>schemaVersion</c> Motif writes in a phonology-examples request.</summary>
    public const int PhonologyExamplesRequestSchemaVersion = 2;
    /// <summary>The grammar facts schema version reported by <c>pangloss --describe</c>.</summary>
    public const int FactsSchemaVersion = 10;
    /// <summary>The grammar facts context version reported by <c>pangloss --describe</c>.</summary>
    public const int FactsContextVersion = 1;
    /// <summary>The first batch TSV version whose <c>--work-columns</c> writes only <c>work_steps</c>, so a headerless row ends with it.</summary>
    public const int BatchTsvWorkColumnsVersion = 5;
    /// <summary>The exact number of fields in a completed batch TSV row without optional columns.</summary>
    public const int BatchTsvCompletionColumnCount = 5;
    /// <summary>The zero-based batch TSV position of the word index.</summary>
    public const int BatchTsvIndexColumn = 0;
    /// <summary>The zero-based batch TSV position of the word text.</summary>
    public const int BatchTsvWordColumn = 1;
    /// <summary>The zero-based batch TSV position of elapsed milliseconds.</summary>
    public const int BatchTsvElapsedMsColumn = 2;
    /// <summary>The zero-based batch TSV position of the completion status.</summary>
    public const int BatchTsvStatusColumn = 3;
    /// <summary>The zero-based batch TSV position of the parse signature.</summary>
    public const int BatchTsvSignatureColumn = 4;

    /// <summary>The ordered field names in a completed batch TSV row.</summary>
    public static ImmutableArray<string> BatchTsvColumns { get; } =
        ["index", "word", "elapsed_ms", "status", "signature"];
}
