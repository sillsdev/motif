using System.Globalization;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands.Queries;

/// <summary>Which word to explain and the morph sequences it was expected to parse as.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Word">The exact word form.</param>
/// <param name="Expect">One to 16 candidates, each <c>morph,morph|morph,…</c>, a morph being a Motif id or a name; see the explain Help page for the spelling.</param>
/// <param name="At"><c>baseline</c> (the default) for the current published Baseline, or a Proposal id for the grammar after it: its Trial copy when current, otherwise a scratch build.</param>
public sealed record WhyNotRequest(string ProjectPath, string Word, IReadOnlyList<string> Expect, string? At = null);

/// <summary>
/// Explains why a word did not parse as the morphs a person expected by asking the PanGloss that parses to judge each
/// candidate. It reads the project's Baseline or Trial copy and changes nothing, and it never reasons about a
/// grammar itself: a failure the parser does not name comes back unknown.
/// </summary>
public static class WhyNotQuery
{
    private const int MaxWordScalars = 256;

    internal const string ListedStemNotApplied =
        "The project's [parser] refuse-listed-stem-guesses setting is on, and why-not does not apply it: " +
        "PanGloss takes no such option here, so a guess the project's parses refuse can show as accepted.";

    /// <summary>Explains a word with the located parser.</summary>
    public static CommandOutcome<WhyNotResponse> Explain(WhyNotRequest request, CancellationToken cancellationToken = default) =>
        Explain(request, PanGlossExecutable.TryLocate(), cancellationToken);

    /// <summary>Explains a word with an explicitly selected parser.</summary>
    public static CommandOutcome<WhyNotResponse> Explain(
        WhyNotRequest request, string? parserPath, CancellationToken cancellationToken = default, Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request) is { Sequences: null } invalid) return invalid.Refusal!;
        using var invoker = new PanGlossInvoker(parserPath);
        return Explain(request, invoker, cancellationToken, notice);
    }

    internal static CommandOutcome<WhyNotResponse> Explain(
        WhyNotRequest request, IPanGlossInvoker invoker, CancellationToken cancellationToken, Action<string>? notice = null)
    {
        var checkedRequest = Check(request);
        if (checkedRequest.Sequences is not { } sequences) return checkedRequest.Refusal!;
        var proposalId = string.IsNullOrWhiteSpace(request.At) || request.At == "baseline" ? null : request.At;
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, TracedGrammar.NoBaseline<WhyNotResponse>(request.ProjectPath), (database, project) =>
        {
            var leaseWait = Contention.AwaitParseLease(database, Contention.Budgets.ProjectParseQueued(), cancellationToken);
            if (leaseWait is ContentionWait<ProjectParseLease>.Refused busy)
                return CommandOutcome<WhyNotResponse>.Refused(busy.Refusal);
            using var parseLease = ((ContentionWait<ProjectParseLease>.Held)leaseWait).Lease;
            var resolved = TracedGrammar.Resolve(database, project, proposalId, cancellationToken, notice);
            if (!resolved.Succeeded) return CommandOutcome<WhyNotResponse>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            using var copy = ScriptSpellingLookup.OpenIfNeeded(database, project, traced.FwDataPath);
            var lookup = ScriptSpellingLookup.Resolve(copy, request.Word);
            if (lookup.Refusal is not null) return CommandOutcome<WhyNotResponse>.Refused(lookup.Refusal);
            var mapped = MapMorphemes(sequences, traced.FwDataPath);
            if (mapped.Refusal is not null) return CommandOutcome<WhyNotResponse>.Refused(mapped.Refusal);
            var candidates = mapped.Candidates!;
            parseLease.Release();
            var answered = Run(invoker, traced.FwDataPath, request.ProjectPath, lookup.Word, candidates,
                traced.Described, cancellationToken);
            if (!answered.Succeeded) return answered;
            var response = NameTraceStops(invoker, traced.FwDataPath, request.ProjectPath, lookup.Word, answered.Value!,
                traced.Described, cancellationToken);
            if (ListedStemGuesses.RefusedFor(project.FullFwDataPath))
                response = response with { Notes = [.. response.Notes, ListedStemNotApplied] };
            return CommandOutcome<WhyNotResponse>.Success(response with { ScriptSpelling = lookup.ScriptSpelling });
        });
    }

    /// <summary>
    /// When a candidate was only called <c>no_morph_match</c> or could not be answered, takes the stop PanGloss recorded for
    /// the word in its rejection trace and puts it in the same rejection. A trace that cannot be had leaves the answer as the
    /// parser gave it and adds a note saying why. It runs under the why-not's own work limit and timeout.
    /// </summary>
    internal static WhyNotResponse NameTraceStops(
        IPanGlossInvoker invoker, string grammarPath, string projectPath, string word, WhyNotResponse response,
        string tracedAgainst, CancellationToken cancellationToken)
    {
        if (!response.Candidates.Any(WhyNotTraceStops.Wants)) return response;
        var trace = RejectionTraceQuery.Run(invoker, grammarPath, projectPath, word, RejectionTraceLimits.MaximumPaths,
            tracedAgainst, cancellationToken, PanGlossRequest.WhyNot.WorkLimit, PanGlossRequest.WhyNot.SequenceTimeoutMs);
        if (trace.Succeeded) return WhyNotTraceStops.Apply(response, trace.Value!);
        return response with
        {
            Notes = [.. response.Notes, "The rejection trace could not run: " + trace.Refusal!.Message +
                " The parser's why-not answer is shown unchanged."],
        };
    }

    /// <summary>Asks the parser about an exact grammar and projects its answer; the seam tests drive without a project.</summary>
    internal static CommandOutcome<WhyNotResponse> Run(
        IPanGlossInvoker invoker, string grammarPath, string projectPath, string word,
        IReadOnlyList<WhyNotCandidate> candidates, string tracedAgainst, CancellationToken cancellationToken)
    {
        var outcome = invoker.RunAsync(new PanGlossRequest.WhyNot(grammarPath, word, candidates), "why-not:" + word,
            cancellationToken).GetAwaiter().GetResult();
        return Shape(outcome, projectPath, word, candidates, tracedAgainst);
    }

    internal static CommandOutcome<WhyNotResponse> Shape(
        PanGlossOutcome outcome, string projectPath, string word, IReadOnlyList<WhyNotCandidate> candidates, string tracedAgainst)
    {
        if (SlotsBusyRefusal.For(outcome, projectPath) is { } busy) return CommandOutcome<WhyNotResponse>.Refused(busy);
        switch (outcome)
        {
            case PanGlossOutcome.Completed completed:
                return WhyNotProjection.TryProject(completed.Output, word, tracedAgainst, candidates,
                    completed.WhyNotKinds ?? [], out var response, out var error)
                    ? CommandOutcome<WhyNotResponse>.Success(response!)
                    : Refuse(RefusalCodes.ExplainMalformed, FailureReason.Refused,
                        "PanGloss's why-not report could not be used: " + error);
            case PanGlossOutcome.Cancelled:
                return Refuse(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled, "The why-not question was cancelled.");
            case PanGlossOutcome.MemoryLimit memory:
                return CommandOutcome<WhyNotResponse>.Refused(ParserMemoryRefusal.From(projectPath, memory.Kill));
            case PanGlossOutcome.Refused refused:
                return CommandOutcome<WhyNotResponse>.Refused(
                    ParserExecutionRefusal.From(RefusalCodes.ExplainInputRefused, projectPath, refused));
            case PanGlossOutcome.Unavailable { MissingCapability: "why-not-guid-choices" } incapable:
                return Refuse(RefusalCodes.ExplainParserUnsupported, FailureReason.Refused,
                    incapable.Detail + " Update PanGloss to a release after 0.27.0 that declares it (why-not slice 4).");
            case PanGlossOutcome.Unavailable { MissingCapability: not null } incapable:
                return Refuse(RefusalCodes.ExplainParserUnsupported, FailureReason.Refused,
                    incapable.Detail + " Update PanGloss to a release whose --describe declares interfaces.whyNot.");
            case PanGlossOutcome.Unavailable unavailable:
                return CommandOutcome<WhyNotResponse>.Refused(new Refusal(RefusalCodes.WordTraceParserUnavailable,
                    FailureReason.Refused, unavailable.Detail, ParserNotFoundFact.Mark(null, unavailable.ExecutableMissing)));
            default:
                return Refuse(RefusalCodes.ExplainUnfinished, FailureReason.Refused, outcome.Message);
        }
    }

    /// <summary>Maps the named morphemes to the parser's identities.</summary>
    private static (IReadOnlyList<WhyNotCandidate>? Candidates, Refusal? Refusal) MapMorphemes(
        IReadOnlyList<ExpectedSequence> sequences, string grammarProjectPath)
    {
        FwdataLexicon lexicon;
        try { lexicon = FwdataLexicon.Read(grammarProjectPath, withForms: true); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, new Refusal(RefusalCodes.ExplainMalformed, FailureReason.Refused,
                $"The project's lexicon could not be read to find the morphemes named in --expect ({exception.Message})."));
        }
        var (candidates, refusal) = WhyNotExpectation.Resolve(sequences, lexicon.Forms!, lexicon.Analyses, lexicon.AnalysisWritingSystems.FirstOrDefault());
        if (refusal is not null) return (null, refusal);
        return WhyNotInput.Problem(candidates!) is { } problem
            ? (null, new Refusal(RefusalCodes.ExplainExpectInvalid, FailureReason.InvalidArgument, problem))
            : (candidates, null);
    }

    private readonly record struct Checked(IReadOnlyList<ExpectedSequence>? Sequences, CommandOutcome<WhyNotResponse>? Refusal);

    private static Checked Check(WhyNotRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Word) || request.Word.EnumerateRunes().Count() > MaxWordScalars ||
            request.Word.StartsWith('-') || request.Word.Any(char.IsWhiteSpace))
            return Invalid($"Give one word of 1 to {MaxWordScalars} characters, with no spaces and not starting with '-'.");
        if (request.Expect is not { Count: > 0 })
            return Invalid("Give at least one candidate with --expect, such as --expect kib,ak,ek.");
        if (request.Expect.Count > WhyNotLimits.MaxCandidates)
            return Invalid($"Give at most {WhyNotLimits.MaxCandidates.ToString(CultureInfo.InvariantCulture)} candidates; there were {request.Expect.Count.ToString(CultureInfo.InvariantCulture)}.");
        if (!string.IsNullOrWhiteSpace(request.At) && request.At != "baseline" && !CanonicalId.TryParse(request.At, out _))
            return Invalid($"'{request.At}' is neither 'baseline' nor a Proposal id.");
        var sequences = new List<ExpectedSequence>(request.Expect.Count);
        foreach (var spec in request.Expect)
        {
            if (spec.Contains('@', StringComparison.Ordinal))
            {
                const string next = "Omit @...; allomorph pins need PanGloss support for allomorph GUIDs.";
                return new Checked(null, Refuse(RefusalCodes.ExplainAllomorphPinUnsupported, FailureReason.Refused,
                    $"'{spec}' pins an allomorph with @, which Motif cannot give the parser yet. Next: {next}", next));
            }
            if (!WhyNotExpectation.TryParse(spec, out var sequence, out var error)) return Invalid(error);
            sequences.Add(sequence!);
        }
        return new Checked(sequences, null);
    }

    private static Checked Invalid(string message) =>
        new(null, Refuse(RefusalCodes.ExplainExpectInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<WhyNotResponse> Refuse(string code, FailureReason reason, string message, string? next = null) =>
        CommandOutcome<WhyNotResponse>.Refused(next is null
            ? new Refusal(code, reason, message)
            : new Refusal(code, reason, message, new Dictionary<string, string> { ["next"] = next }));
}
