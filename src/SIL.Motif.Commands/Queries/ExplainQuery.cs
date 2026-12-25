using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>Which parser question to ask about one word or one morpheme, and in which grammar state.</summary>
/// <param name="ProjectPath">The recorded project path; not needed to load a saved trace.</param>
/// <param name="Word">The exact word form to explain. Give exactly one of word, morpheme, batch or load.</param>
/// <param name="Morpheme">The root to generate forms for: an entry guid or Motif id, <c>entry:msa</c>, or a form in the lexicon.</param>
/// <param name="With">Morphemes generated with the root, in order, each named like the root; only with morpheme.</param>
/// <param name="Expect">One to 16 morph sequences the word was expected to parse as, each <c>morph,morph|morph,...</c>; with word this asks why not.</param>
/// <param name="Batch">A JSONL file of morpheme rows (entry or sense, and a cell of affixes) to generate in one run; needs out.</param>
/// <param name="Load">A saved trace file to read back, with no project and no parser.</param>
/// <param name="At"><c>baseline</c> (the default) for the current published Baseline, or a Proposal id for the grammar after it: its Trial copy when current, otherwise a scratch build.</param>
/// <param name="Vs">With word and a Proposal id in at, <c>baseline</c> compares the word's Readings after the Proposal with the Baseline's and says why each lost one was lost.</param>
/// <param name="Show">What to show about a word: <c>paths</c> (the default) where each candidate path stopped, <c>steps</c> the full trace of attempts, <c>forms</c> the forms generated from each analysis, or <c>work</c> the grammar objects that spent the word's parser work.</param>
/// <param name="MaxPaths">The most terminal paths to read, 1 through 64; paths and the comparison only.</param>
/// <param name="MaxWork">Lowers PanGloss's generation work cap for each request; morpheme, batch and show=forms only.</param>
/// <param name="TimeoutMs">The wall-clock deadline for each generate request, 1 through 240000; morpheme, batch and show=forms only.</param>
/// <param name="Out">A file for the full answer. For a word or morpheme it receives the whole JSON and the reply carries a receipt (path, bytes, sha256); for a batch it receives one JSON row per line.</param>
/// <param name="Force">Overwrite the out file when it exists; otherwise that is refused and nothing is written.</param>
/// <param name="Limit">The most rows each list shows on a page, 1 or more; the reply still stops at 8 KB.</param>
/// <param name="Cursor">The nextCursor of an earlier page of the same call; the reply stops at 8 KB and names it when rows remain.</param>
public sealed record ExplainRequest(
    string? ProjectPath,
    string? Word = null,
    string? Morpheme = null,
    IReadOnlyList<string>? With = null,
    IReadOnlyList<string>? Expect = null,
    string? Batch = null,
    string? Load = null,
    string? At = null,
    string? Vs = null,
    string? Show = null,
    int? MaxPaths = null,
    long? MaxWork = null,
    int? TimeoutMs = null,
    string? Out = null,
    bool Force = false,
    string? Cursor = null,
    int? Limit = null);

/// <summary>The question an explain request asks, which decides the engine that answers it.</summary>
public enum ExplainKind
{
    /// <summary>Where PanGloss's parse of the word stopped, path by path.</summary>
    Paths,
    /// <summary>The word's full trace of attempts, as Try a Word reads it.</summary>
    Steps,
    /// <summary>The forms generated from each analysis of the word.</summary>
    WordForms,
    /// <summary>Why the word did not parse as the expected morphs.</summary>
    WhyNot,
    /// <summary>Why the word lost Readings after a Proposal.</summary>
    WhyLost,
    /// <summary>The forms generated for a root and the morphemes added to it.</summary>
    Morpheme,
    /// <summary>Forms generated for many rows in one run.</summary>
    Batch,
    /// <summary>A saved trace read back.</summary>
    Load,
}

/// <summary>
/// Asks PanGloss why something happened to one word or one morpheme, and says which grammar state it asked about.
/// One request names one subject; the options that belong to a different question are refused with the allowed set
/// and a worked call. It reads the project and changes nothing.
/// </summary>
public static class ExplainQuery
{
    private static readonly string[] Words = ["--word", "--morpheme", "--batch", "--load"];

    /// <summary>The kind a request asks, or the refusal that names what it may carry.</summary>
    public static (ExplainKind? Kind, Refusal? Refusal) Classify(ExplainRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var subjects = new[] { request.Word, request.Morpheme, request.Batch, request.Load }.Count(value => value is not null);
        if (subjects != 1)
            return (null, Invalid("Give exactly one of --word, --morpheme, --batch or --load.", Words,
                "motif explain --word <word> --project <fwdata>"));
        var expect = request.Expect is { Count: > 0 };
        if (request.Load is not null)
            return Only(request, ExplainKind.Load, "--load", ["--load", "--out", "--force", "--cursor", "--limit"],
                "motif explain --load <trace.json>", requiresProject: false);
        if (request.Batch is not null)
        {
            if (request.Out is null)
                return (null, Invalid("--batch writes its rows to --out, so give --out <rows-out.jsonl>.",
                    ["--batch", "--project", "--out", "--force", "--at", "--timeout-ms", "--max-work"],
                    "motif explain --batch <rows.jsonl> --project <fwdata> --out <rows-out.jsonl>"));
            return Only(request, ExplainKind.Batch, "--batch",
                ["--batch", "--project", "--out", "--force", "--at", "--timeout-ms", "--max-work"],
                "motif explain --batch <rows.jsonl> --project <fwdata> --out <rows-out.jsonl>");
        }
        if (request.Morpheme is not null)
            return Only(request, ExplainKind.Morpheme, "--morpheme",
                ["--morpheme", "--with", "--project", "--at", "--timeout-ms", "--max-work", "--out", "--force", "--cursor", "--limit"],
                "motif explain --morpheme <root> --with <morpheme> --project <fwdata>");
        if (expect)
            return Only(request, ExplainKind.WhyNot, "--word with --expect",
                ["--word", "--expect", "--project", "--at", "--out", "--force", "--cursor", "--limit"],
                "motif explain --word <word> --expect <morphs> --project <fwdata>");
        if (request.Vs is not null)
        {
            if (request.Vs != "baseline")
                return (null, Invalid($"--vs takes baseline, not '{request.Vs}': a Proposal's lost Readings are compared with the Baseline.",
                    ["baseline"], "motif explain --word <word> --at <proposal-id> --vs baseline --project <fwdata>"));
            if (string.IsNullOrWhiteSpace(request.At) || request.At == "baseline")
                return (null, Invalid("--vs baseline compares a Proposal with the Baseline, so --at must be a Proposal id.",
                    ["--at <proposal-id>"], "motif explain --word <word> --at <proposal-id> --vs baseline --project <fwdata>"));
            return Only(request, ExplainKind.WhyLost, "--word with --vs",
                ["--word", "--at", "--vs", "--project", "--max-paths", "--out", "--force", "--cursor", "--limit"],
                "motif explain --word <word> --at <proposal-id> --vs baseline --project <fwdata>");
        }
        return request.Show switch
        {
            null or "paths" => Only(request, ExplainKind.Paths, "--word",
                ["--word", "--project", "--at", "--max-paths", "--show", "--out", "--force", "--cursor", "--limit"],
                "motif explain --word <word> --project <fwdata>"),
            "steps" => Only(request, ExplainKind.Steps, "--word --show steps",
                ["--word", "--project", "--at", "--show", "--out", "--force", "--cursor", "--limit"],
                "motif explain --word <word> --show steps --project <fwdata>"),
            "forms" => Only(request, ExplainKind.WordForms, "--word --show forms",
                ["--word", "--project", "--at", "--show", "--timeout-ms", "--max-work", "--out", "--force", "--cursor", "--limit"],
                "motif explain --word <word> --show forms --project <fwdata>"),
            _ => (null, Invalid($"--show takes paths, steps or forms, not '{request.Show}'.", ["paths", "steps", "forms"],
                "motif explain --word <word> --show steps --project <fwdata>")),
        };
    }

    /// <summary>The parse alone: outputs and search, with no path trace, for a word asked without --max-paths.</summary>
    public static RejectionTraceResponse WithoutPaths(RejectionTraceResponse traced) => traced with
    {
        Paths = [],
        Bound = new RejectionTraceBound(0, traced.Bound.TerminalPathsRetained, 0, traced.Bound.TerminalPathsRetained,
            traced.Bound.OutputsShown, traced.Bound.OutputsOmittedByCap),
    };

    /// <summary>Runs the request with the located parser.</summary>
    public static CommandOutcome<object> Run(ExplainRequest request, Actor actor, CancellationToken cancellationToken = default,
        Action<string>? notice = null) =>
        Run(request, actor, SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate(), cancellationToken, notice);

    /// <summary>Runs the request with an explicitly selected parser, or the located parser when <see langword="null"/>.</summary>
    /// <returns>The typed response of the question asked, or a parse.already-running refusal naming the call to repeat when the project parser stayed busy.</returns>
    public static CommandOutcome<object> Run(ExplainRequest request, Actor actor, string? parserPath, CancellationToken cancellationToken = default,
        Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.Check(request.Load, request.ProjectPath, actor, argument: "load") is { } loadRefused)
            return CommandOutcome<object>.Refused(loadRefused);
        if (ReadFileGuard.Check(request.Batch, request.ProjectPath, actor, argument: "batch") is { } batchRefused)
            return CommandOutcome<object>.Refused(batchRefused);
        var (kind, refusal) = Classify(request);
        if (kind is null) return CommandOutcome<object>.Refused(refusal!);
        if (kind.Value != ExplainKind.Load)
            parserPath ??= SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate();
        var at = request.At;
        var proposal = string.IsNullOrWhiteSpace(at) || at == "baseline" ? null : at;
        var started = DateTime.UtcNow;
        CommandOutcome<object> answered = kind.Value switch
        {
            ExplainKind.Paths => Lift(RejectionTraceQuery.Parse(
                new ParseTraceRequest(request.ProjectPath!, request.Word!, at, request.MaxPaths, MorphLine: true), parserPath, cancellationToken, notice)),
            ExplainKind.Steps => Lift(WordTraceQuery.Query(
                new WordTraceRequest(request.ProjectPath!, request.Word!, proposal), parserPath, cancellationToken, notice: notice)),
            ExplainKind.WordForms => Lift(FormsExplainQuery.Explain(
                new FormsExplainRequest(request.ProjectPath!, null, [], request.Word, at, request.TimeoutMs, request.MaxWork),
                parserPath, cancellationToken, notice)),
            ExplainKind.WhyNot => Lift(WhyNotQuery.Explain(
                new WhyNotRequest(request.ProjectPath!, request.Word!, request.Expect!, at), parserPath, cancellationToken, notice)),
            ExplainKind.WhyLost => Lift(WhyLostQuery.Compare(
                new WhyLostRequest(request.ProjectPath!, request.Word!, at!, request.MaxPaths), parserPath, cancellationToken, notice)),
            ExplainKind.Morpheme => Lift(FormsExplainQuery.Explain(
                new FormsExplainRequest(request.ProjectPath!, request.Morpheme, request.With ?? [], null, at,
                    request.TimeoutMs, request.MaxWork), parserPath, cancellationToken, notice)),
            ExplainKind.Batch => Lift(GenerateBatchQuery.Run(
                new GenerateBatchRequest(request.ProjectPath!, request.Batch!, request.Out!, at, request.TimeoutMs,
                    request.MaxWork, request.Force), actor, parserPath, cancellationToken, notice)),
            _ => Lift(WordTraceQuery.Load(new WordTraceLoadRequest(request.Load!))),
        };
        if (kind.Value == ExplainKind.Paths && request.MaxPaths is null && answered.Value is RejectionTraceResponse plain)
            answered = CommandOutcome<object>.Success(WithoutPaths(plain));
        if (answered.Refusal is { Code: RefusalCodes.ParseAlreadyRunning } busy)
        {
            if (cancellationToken.IsCancellationRequested)
                return CommandOutcome<object>.Refused(new Refusal(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled,
                    "The explain was cancelled while it waited for its turn on the project's parser."));
            var waited = (int)Math.Round((DateTime.UtcNow - started).TotalSeconds);
            const string next = "Run the same explain call again; it joins the queue again.";
            return CommandOutcome<object>.Refused(new Refusal(busy.Code, busy.Reason,
                busy.Message + " This explain waited " + waited.ToString(CultureInfo.InvariantCulture)
                + " s for its turn and was not run. Next: " + next,
                new Dictionary<string, string> { ["waitedSeconds"] = waited.ToString(CultureInfo.InvariantCulture), ["next"] = next }));
        }
        return answered;
    }

    private static CommandOutcome<object> Lift<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static (ExplainKind? Kind, Refusal? Refusal) Only(
        ExplainRequest request, ExplainKind kind, string what, string[] allowed, string worked, bool requiresProject = true)
    {
        var given = new List<(string Flag, bool Present)>
        {
            ("--word", request.Word is not null), ("--morpheme", request.Morpheme is not null),
            ("--batch", request.Batch is not null), ("--load", request.Load is not null),
            ("--with", request.With is { Count: > 0 }), ("--expect", request.Expect is { Count: > 0 }),
            ("--at", request.At is not null), ("--vs", request.Vs is not null), ("--show", request.Show is not null),
            ("--max-paths", request.MaxPaths is not null), ("--max-work", request.MaxWork is not null),
            ("--timeout-ms", request.TimeoutMs is not null), ("--out", request.Out is not null),
            ("--force", request.Force), ("--cursor", request.Cursor is not null), ("--limit", request.Limit is not null),
            ("--project", request.ProjectPath is not null),
        };
        var allowedFlags = allowed.Select(flag => flag.Split(' ')[0]).ToHashSet(StringComparer.Ordinal);
        if (given.FirstOrDefault(item => item.Present && !allowedFlags.Contains(item.Flag)) is { Flag: not null } stray &&
            stray.Present)
            return (null, Invalid($"{stray.Flag} does not belong to {what}.", allowed, worked));
        if (requiresProject && string.IsNullOrWhiteSpace(request.ProjectPath))
            return (null, Invalid($"{what} needs --project.", allowed, worked));
        if (request.Force && request.Out is null)
            return (null, Invalid("--force overwrites the --out file, so give --out too.", allowed, worked));
        if (request.MaxPaths is { } paths && (paths < 1 || paths > RejectionTraceLimits.MaximumPaths))
            return (null, Invalid($"--max-paths takes 1 through {RejectionTraceLimits.MaximumPaths.ToString(CultureInfo.InvariantCulture)}, not {paths.ToString(CultureInfo.InvariantCulture)}.",
                allowed, worked));
        return (kind, null);
    }

    private static Refusal Invalid(string message, IEnumerable<string> allowed, string worked) =>
        new(RefusalCodes.ExplainRequestInvalid, FailureReason.InvalidArgument, message + " Next: " + worked,
            new Dictionary<string, string> { ["allowed"] = string.Join(", ", allowed), ["next"] = worked });
}
