using System.Text.RegularExpressions;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Contract.Jobs;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// What one PanGloss invocation came to. Exactly one case, never an exception: a caller pattern-matches
/// and maps the failure cases to its own Refusal codes.
/// </summary>
public abstract record PanGlossOutcome
{
    private PanGlossOutcome() { }

    /// <summary>One human sentence saying what happened, suitable for a Refusal's message.</summary>
    public abstract string Message { get; }

    /// <summary>Reports the resource limits and process-tree controls applied to this invocation.</summary>
    public PanGlossContainmentReport? Containment { get; init; }

    /// <summary>The request wrote what it promised, including a grammar-health report that contains errors.</summary>
    /// <param name="Output">What the subcommand produced: the TSV rows of
    /// <c>batch</c>, nothing for <c>import</c>.</param>
    /// <param name="StandardError">Everything the parser wrote to its error stream, kept for its warnings.</param>
    /// <param name="Elapsed">Wall-clock time from process start to exit.</param>
    public sealed record Completed(string Output, string StandardError, TimeSpan Elapsed) : PanGlossOutcome
    {
        /// <summary>
        /// Whether the parser says it built the grammar without the project's writing systems, so nothing counted
        /// or parsed from it stands for the project.
        /// </summary>
        public bool ReadInPart => StandardError.Contains("Writing-system data for FieldWorks project", StringComparison.Ordinal);

        /// <summary>Retained batch evidence when the caller requested an artifact directory.</summary>
        public BatchInvocationEvidence? BatchEvidence { get; init; }
        /// <summary>Validated phonology evidence with independent invocation bindings.</summary>
        public Assess.PhonologyMeasurement? Phonology { get; init; }
        public string? MorphologyOutput { get; init; }

        /// <summary>The failure kinds the parser declared it answers, kept with a why-not report.</summary>
        public IReadOnlyList<string>? WhyNotKinds { get; init; }

        /// <summary>
        /// The rejection reasons the parser's description lists for its diagnostic capture, kept with a rejection trace;
        /// null when the description lists none.
        /// </summary>
        public IReadOnlyList<string>? DescribedRejectReasons { get; init; }
        internal GrammarFactsArtifact? FactsArtifact { get; init; }

        /// <summary>The validated facts database written by a <c>facts</c> request.</summary>
        public PanGlossFactsArtifact? Facts { get; init; }

        /// <summary>Owns retained facts output until the caller copies it into a published evidence bundle.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Assess.AssessmentArtifactLease? FactsArtifactLease { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        internal Assess.AssessmentArtifactLease? ArtifactLease { get; init; }

        public override string Message => "The parser completed.";
    }

    /// <summary>The parser exited nonzero. Its own words are in <see cref="StandardError"/>.</summary>
    public sealed record Refused(int ExitCode, string StandardError, string StandardOutput, string Detail)
        : PanGlossOutcome
    {
        /// <summary>Termination and memory failures take precedence over otherwise usable parser output.</summary>
        public JobFailureCategory FailureCategory => Classify(ExitCode, StandardError, TerminationSignal);

        /// <summary>The terminating Unix signal retained by containment, independently of the diagnostic exit number.</summary>
        public int? TerminationSignal { get; init; }

        public override string Message => FailureCategory switch
        {
            JobFailureCategory.ParserKilled => TerminationSignal is { } signal
                ? $"PanGloss was killed by signal {signal} (diagnostic exit {ExitCode}). " + Detail
                : $"PanGloss was killed or terminated (exit {ExitCode}). " + Detail,
            JobFailureCategory.OutOfMemory => $"PanGloss ran out of memory (exit {ExitCode}). " + Detail,
            _ => Detail,
        };

        internal static JobFailureCategory Classify(int exitCode, string standardError, int? terminationSignal = null)
        {
            if (exitCode == 0 && terminationSignal is null) return JobFailureCategory.None;
            var status = unchecked((uint)exitCode);
            if (exitCode == PanGlossError.OutOfMemoryExit ||
                status is 0xC0000017 or 0xC000009A or 0xC000012D or 0x8007000E ||
                HasMemoryFailureRecord(standardError))
                return JobFailureCategory.OutOfMemory;
            return terminationSignal is not null ||
                exitCode == -1 || status is >= 0xC0000000 and <= 0xCFFFFFFF ||
                status is 0x40010004 or 0x40010008
                ? JobFailureCategory.ParserKilled : JobFailureCategory.ParserRefusal;
        }

        private static bool HasMemoryFailureRecord(string standardError) => standardError.Split('\n').Any(line =>
            Regex.IsMatch(line.Trim(),
                @"\A(?:Out of memory\.|memory allocation of [0-9]+ bytes failed|(?:Unhandled exception\. |---> )?System\.OutOfMemoryException(?:: .*)?)\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
    }

    /// <summary>The parser exited zero but did not write what the request promised — never read as success.</summary>
    public sealed record Incomplete(string Detail, string StandardError) : PanGlossOutcome
    {
        public PanGlossIncompleteCause Cause { get; init; } = PanGlossIncompleteCause.InvalidEvidence;

        /// <summary>Whether the parser was asked to stop and could not be shown gone.</summary>
        public bool TerminationUnconfirmed { get; init; }

        /// <summary>Whether a batch returned <c>NOTPARSED</c> rows even though Motif passed <c>--max-words all</c>.</summary>
        public bool WordsUnparsed { get; init; }

        public override string Message => Detail;
    }

    /// <summary>Whether what the parser wrote says the folder it was writing to ran out of room.</summary>
    public static bool RanOutOfRoom(string parserWords) =>
        parserWords.Contains("os error 28", StringComparison.Ordinal) ||
        parserWords.Contains("database or disk is full", StringComparison.Ordinal);

    /// <summary>No parser ran: the executable is absent or would not start.</summary>
    public sealed record Unavailable(string Detail) : PanGlossOutcome
    {
        public override string Message => Detail;

        /// <summary>The system's reason when the executable was there but its process did not start, else null.</summary>
        public string? StartFailure { get; init; }

        /// <summary>Whether the cause is that no executable was found, rather than one that would not run.</summary>
        public bool ExecutableMissing { get; init; }

        /// <summary>The parser capability the executable lacks, or null when the cause is something else.</summary>
        public string? MissingCapability { get; init; }

        /// <summary>Whether the caller's bounded wait for the machine's parser slots ran out before any parser started.</summary>
        public bool SlotsBusy { get; init; }
    }

    /// <summary>The wall-clock cap expired and the process tree was killed.</summary>
    public sealed record TimedOut(TimeSpan Cap, string Detail) : PanGlossOutcome
    {
        public override string Message => Detail;
    }

    /// <summary>Motif stopped the parser because it passed the memory ceiling; see <see cref="PanGlossMemoryKill"/>.</summary>
    public sealed record MemoryLimit(PanGlossMemoryKill Kill) : PanGlossOutcome
    {
        public override string Message => Kill.Describe();
    }

    /// <summary>The caller cancelled; if a process had started, its tree was killed.</summary>
    public sealed record Cancelled : PanGlossOutcome
    {
        public override string Message => "The parser run was cancelled.";
    }
}

/// <summary>Validated identity and digest details for one PanGloss grammar-facts database.</summary>
/// <param name="Path">The retained SQLite file path.</param>
/// <param name="SchemaVersion">The exact facts schema generation in the file.</param>
/// <param name="SourceSha256">The digest of the Snapshot bytes consumed by PanGloss.</param>
/// <param name="ModelFingerprint">PanGloss's fingerprint of the compiled model.</param>
/// <param name="OutputBytes">The closed file's byte count.</param>
/// <param name="OutputSha256">The closed file's SHA-256 digest.</param>
public sealed record PanGlossFactsArtifact(string Path, int SchemaVersion, string SourceSha256,
    string ModelFingerprint, long OutputBytes, string OutputSha256);

/// <summary>The typed distinction between unusable evidence and failed invocation infrastructure.</summary>
public enum PanGlossIncompleteCause { InvalidEvidence, Infrastructure }
