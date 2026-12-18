using System.Globalization;
using System.Text.Json;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands.Queries;

/// <summary>Which forms to explain: a root morpheme, or a word whose analyses are explained one by one.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Morpheme">The root: an entry guid or Motif id, <c>entry:msa</c>, or a form in the lexicon. Null when <paramref name="Word"/> is given.</param>
/// <param name="With">Morphemes generated with the root, in request order, named like the root; empty for the root alone.</param>
/// <param name="Word">A word to parse; each of its analyses is generated from its own morphemes. Null when <paramref name="Morpheme"/> is given.</param>
/// <param name="At"><c>baseline</c> (the default) for the current published Baseline, or a Proposal id for the grammar after it: its Trial copy when current, otherwise a scratch build.</param>
/// <param name="TimeoutMs">The wall-clock deadline for each generate request, 1 through 240000; omitted is 30000. Past it PanGloss stops with <c>deadline</c> and returns what it found.</param>
/// <param name="MaxWork">Lowers PanGloss's generation work cap for each request; omitted sends none, so PanGloss's own cap applies.</param>
public sealed record FormsExplainRequest(
    string ProjectPath, string? Morpheme, IReadOnlyList<string> With, string? Word = null, string? At = null,
    int? TimeoutMs = null, long? MaxWork = null);

/// <summary>One set of morphemes to generate together.</summary>
/// <param name="Morphemes">The root first, then the morphemes added to it, in request order.</param>
/// <param name="Alternate">When the order of <paramref name="Morphemes"/> is a guess (a word with affixes on both sides of the stem), the same morphemes in the other order worth trying if the first generates nothing; null otherwise.</param>
internal sealed record FormsContextPlan(IReadOnlyList<ResolvedMorpheme> Morphemes, IReadOnlyList<ResolvedMorpheme>? Alternate = null)
{
    internal string Key => string.Join(" ", Morphemes.Select(morpheme => morpheme.Id));
}

/// <summary>
/// Chooses the sets of morphemes a root is generated in. The only planner today is the caller's own explicit list.
/// Rule-chosen test roots, which trigger each rule environment at the morpheme edges, plug in here as another planner
/// once PanGloss's <c>effects</c> op can name the rules.
/// </summary>
internal interface IFormsContextPlanner
{
    /// <summary>The contexts to generate <paramref name="root"/> in, in the order they are reported.</summary>
    IReadOnlyList<FormsContextPlan> Plan(ResolvedMorpheme root);
}

/// <summary>The one context the caller named: the root with exactly the morphemes listed.</summary>
internal sealed class ExplicitContextPlanner(IReadOnlyList<ResolvedMorpheme> with) : IFormsContextPlanner
{
    public IReadOnlyList<FormsContextPlan> Plan(ResolvedMorpheme root) => [new FormsContextPlan([root, .. with])];
}

/// <summary>Where a <c>generate</c> op is sent; the seam the tests drive without a resident parser.</summary>
internal interface IFormsGenerator
{
    /// <summary>The version of the PanGloss that answers, or <c>unknown</c>.</summary>
    string ParserVersion { get; }

    /// <summary>Why the version is unknown (a probe timeout), or null; the answer carries it as a warning.</summary>
    string? VersionWarning => null;

    Task<WarmGenerateResult> GenerateAsync(ServeGenerateRequest request, CancellationToken cancellationToken);
}

/// <summary>Sends each request to one resident <c>pangloss serve</c> that holds the grammar.</summary>
internal sealed class ResidentFormsGenerator(
    WarmPanGlossPool pool, string grammarPath, string stateToken, string parserVersion, string? versionWarning = null) : IFormsGenerator
{
    public string ParserVersion { get; } = parserVersion;

    public string? VersionWarning { get; } = versionWarning;

    public Task<WarmGenerateResult> GenerateAsync(ServeGenerateRequest request, CancellationToken cancellationToken) =>
        pool.TryGenerateAsync(grammarPath, stateToken, grammarPath, request, cancellationToken);
}

/// <summary>
/// Explains the forms PanGloss generates for a morpheme: every surface it reaches in each context, the allomorphs it
/// chose, and the rules that fired in order. It asks the resident PanGloss that parses to generate with a rule trace
/// and reports what it answered; it never reasons about the grammar itself, and a stop is reported, never hidden.
/// </summary>
public static class FormsExplainQuery
{
    private const int MaxWordScalars = 256;

    /// <summary>The deadline sent with each generate request when the caller names none.</summary>
    internal const int DefaultTimeoutMs = 30000;

    private const int MaxTimeoutMs = 240000;

    /// <summary>The stop reason of a result whose planned contexts were not all generated because PanGloss refused one.</summary>
    internal const string ContextRejected = "context_rejected";

    /// <summary>Explains with the located parser.</summary>
    public static CommandOutcome<FormsExplainResponse> Explain(
        FormsExplainRequest request, CancellationToken cancellationToken = default) =>
        Explain(request, PanGlossExecutable.TryLocate(), cancellationToken);

    /// <summary>Explains with an explicitly selected parser.</summary>
    public static CommandOutcome<FormsExplainResponse> Explain(
        FormsExplainRequest request, string? parserPath, CancellationToken cancellationToken = default, Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request) is { } invalid) return invalid;
        if (parserPath is null)
            return CommandOutcome<FormsExplainResponse>.Refused(new Refusal(RefusalCodes.WordTraceParserUnavailable,
                FailureReason.Refused, PanGlossExecutable.NotFoundMessage, ParserNotFoundFact.Mark(null, true)));
        var proposalId = ProposalOf(request.At);

        IReadOnlyList<WordAnalysis>? analyses = null;
        if (request.Word is { } word)
        {
            var traced = WordTraceQuery.Query(new WordTraceRequest(request.ProjectPath, word, proposalId), parserPath,
                cancellationToken, notice: notice);
            if (!traced.Succeeded) return CommandOutcome<FormsExplainResponse>.Refused(traced.Refusal!);
            analyses = WordAnalyses(traced.Value!);
        }

        return ProjectStoreCommand.ReadExisting(request.ProjectPath, TracedGrammar.NoBaseline<FormsExplainResponse>(request.ProjectPath), (database, project) =>
        {
            var leaseWait = Contention.AwaitParseLease(database, Contention.Budgets.ProjectParseQueued(), cancellationToken);
            if (leaseWait is ContentionWait<ProjectParseLease>.Refused busy)
                return CommandOutcome<FormsExplainResponse>.Refused(busy.Refusal);
            using var parseLease = ((ContentionWait<ProjectParseLease>.Held)leaseWait).Lease;
            var resolved = TracedGrammar.Resolve(database, project, proposalId, cancellationToken, notice);
            if (!resolved.Succeeded) return CommandOutcome<FormsExplainResponse>.Refused(resolved.Refusal!);
            using var traced = resolved.Value!;
            var grammarPath = traced.FwDataPath;

            ResolvedPlan plan;
            try
            {
                using var reader = BaselineReadCache.Open(grammarPath);
                var planned = Plan(reader.Cache, request, analyses);
                if (planned.Refusal is { } refusal) return CommandOutcome<FormsExplainResponse>.Refused(refusal);
                plan = planned.Plan!;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Refuse(RefusalCodes.ExplainFormsUnfinished, FailureReason.Refused,
                    "Motif could not read its saved copy of the project: " + exception.Message);
            }

            var grammarHash = BatchInvocationEvidence.DigestSource(grammarPath);
            var (version, versionWarning) = ParserVersionNote.Read(parserPath);
            using var pool = new WarmPanGlossPool(parserPath);
            var generator = new ResidentFormsGenerator(pool, grammarPath, grammarHash, version, versionWarning);
            return Run(generator, plan, grammarHash, traced.Described, cancellationToken,
                request.TimeoutMs ?? DefaultTimeoutMs, request.MaxWork);
        });
    }

    /// <summary>The analyses of a parsed word that name every morph by FieldWorks identity.</summary>
    internal sealed record WordAnalysis(string Reading, IReadOnlyList<(string? EntryId, string? MsaId, string? Form)> Morphs);

    internal static IReadOnlyList<WordAnalysis> WordAnalyses(WordTraceResponse response) =>
        response.Reading.Analyses.Select(analysis => new WordAnalysis(
            string.Join(' ', analysis.Morphs.Select(morph => morph.Headword ?? morph.Form ?? "?")),
            analysis.Morphs.Select(morph => (morph.EntryId, morph.MsaId, morph.Headword ?? morph.Form)).ToArray())).ToArray();

    /// <summary>What to generate: the contexts, with the words that gave rise to them and any analysis that could not be named.</summary>
    internal sealed record ResolvedPlan(
        string? Morpheme, string? Word, IReadOnlyList<FormsContextPlan> Contexts, IReadOnlyList<FormsExplainSkipped> Skipped);

    private readonly record struct Planned(ResolvedPlan? Plan, Refusal? Refusal);

    private static Planned AsPlanned(this (ResolvedPlan? Plan, Refusal? Refusal) pair) => new(pair.Plan, pair.Refusal);

    private static Planned Plan(SIL.LCModel.LcmCache cache, FormsExplainRequest request, IReadOnlyList<WordAnalysis>? analyses)
    {
        if (request.Word is { } word)
            return PlanWord(spec => FormsMorphemeResolver.Resolve(cache, spec, asRoot: false), word, analyses ?? []).AsPlanned();
        var root = FormsMorphemeResolver.Resolve(cache, request.Morpheme!, asRoot: true);
        if (root.Refusal is { } rootRefusal) return new Planned(null, rootRefusal);
        var with = new List<ResolvedMorpheme>();
        foreach (var spec in request.With)
        {
            var found = FormsMorphemeResolver.Resolve(cache, spec, asRoot: false);
            if (found.Refusal is { } refusal) return new Planned(null, refusal);
            with.Add(found.Morpheme!);
        }
        IFormsContextPlanner planner = new ExplicitContextPlanner(with);
        return new Planned(new ResolvedPlan(request.Morpheme, null, planner.Plan(root.Morpheme!), []), null);
    }

    /// <summary>
    /// Puts a parse's morphemes, listed in surface order, into the order generation takes them: outermost-applied first
    /// (HermitCrab applies the last listed first). Prefixes stand left of the stem, so outermost-first is their surface order;
    /// suffixes stand right of it, so outermost-first is the reverse of theirs. The parse does not record how prefixes and
    /// suffixes interleave, so a word with both gets prefixes first and the suffix-first order as <see cref="FormsContextPlan.Alternate"/>.
    /// </summary>
    internal static FormsContextPlan ApplicationOrder(IReadOnlyList<ResolvedMorpheme> surfaceOrder, int stemIndex)
    {
        var stem = surfaceOrder[stemIndex];
        var prefixes = surfaceOrder.Take(stemIndex).ToArray();
        var suffixes = surfaceOrder.Skip(stemIndex + 1).Reverse().ToArray();
        var primary = new FormsContextPlan([stem, .. prefixes, .. suffixes]);
        return prefixes.Length > 0 && suffixes.Length > 0
            ? primary with { Alternate = [stem, .. suffixes, .. prefixes] }
            : primary;
    }

    internal static (ResolvedPlan? Plan, Refusal? Refusal) PlanWord(Func<string, MorphemeLookup> resolve, string word, IReadOnlyList<WordAnalysis> analyses)
    {
        var contexts = new Dictionary<string, FormsContextPlan>(StringComparer.Ordinal);
        var skipped = new List<FormsExplainSkipped>();
        foreach (var analysis in analyses)
        {
            var named = new List<ResolvedMorpheme>();
            string? why = null;
            foreach (var (entryId, msaId, form) in analysis.Morphs)
            {
                if (entryId is null || msaId is null ||
                    !FormsMorphemeResolver.TryGuid(entryId, out var entry) || !FormsMorphemeResolver.TryGuid(msaId, out var msa))
                {
                    why = $"'{form ?? "?"}' has no lexicon identity (the parser guessed it).";
                    break;
                }
                var found = resolve(entry + ":" + msa);
                if (found.Refusal is { } refusal)
                {
                    why = refusal.Message;
                    break;
                }
                named.Add(found.Morpheme!);
            }
            if (why is null && named.FindIndex(morpheme => morpheme.MsaClass == ResolvedMorpheme.StemClass) is var at and >= 0)
            {
                var plan = ApplicationOrder(named, at);
                contexts.TryAdd(plan.Key, plan);
                continue;
            }
            skipped.Add(new FormsExplainSkipped(analysis.Reading, why ?? "The analysis has no stem."));
        }
        if (contexts.Count == 0)
            return (null, new Refusal(RefusalCodes.ExplainNoReading, FailureReason.NotFound,
                analyses.Count == 0
                    ? $"PanGloss gave '{word}' no analysis to generate from."
                    : $"None of the {analyses.Count.ToString(CultureInfo.InvariantCulture)} analyses of '{word}' could be named in the lexicon: " +
                      string.Join(" ", skipped.Select(item => $"[{item.Reading}] {item.Reason}")),
                new Dictionary<string, string> { ["word"] = word }));
        return (new ResolvedPlan(null, word, contexts.Values.OrderBy(plan => plan.Key, StringComparer.Ordinal).ToArray(),
            skipped.OrderBy(item => item.Reading, StringComparer.Ordinal).ToArray()), null);
    }

    /// <summary>Generates every planned context and projects the answers; the seam the tests drive without a project.</summary>
    internal static CommandOutcome<FormsExplainResponse> Run(IFormsGenerator generator, ResolvedPlan plan,
        string grammarHash, string tracedAgainst, CancellationToken cancellationToken,
        int wordTimeoutMs = DefaultTimeoutMs, long? maxWork = null)
    {
        var contexts = new List<FormsExplainContext>();
        var skipped = new List<FormsExplainSkipped>(plan.Skipped);
        var orderWarnings = new List<string>();
        Refusal? firstRejection = null;
        foreach (var context in plan.Contexts)
        {
            var request = new ServeGenerateRequest(context.Morphemes[0].ToRequest(),
                context.Morphemes.Skip(1).Select(morpheme => morpheme.ToRequest()).ToArray(),
                MaxWork: maxWork, WordTimeoutMs: wordTimeoutMs);
            var answer = generator.GenerateAsync(request, cancellationToken).GetAwaiter().GetResult();
            switch (answer)
            {
                case WarmGenerateResult.Completed completed:
                    if (!FormsExplainProjection.TryProject(completed.Json, context.Morphemes, out var projected, out var error))
                        return Refuse(RefusalCodes.ExplainFormsMalformed, FailureReason.Refused,
                            "PanGloss's generate reply is malformed (" + error + "). This is a PanGloss reply-shape problem; report it to PanGloss with this field name.");
                    contexts.Add(projected!);
                    if (plan.Word is not null && projected!.Surfaces.Count == 0 && projected.Complete)
                    {
                        // A stop skips the extra generate, as batch does.
                        var stopped = cancellationToken.IsCancellationRequested || contexts.Any(earlier => !earlier.Complete);
                        var (warning, probeCancelled) = EmptyOrderWarning(generator, context, wordTimeoutMs, maxWork, stopped, cancellationToken);
                        if (probeCancelled)
                            return Refuse(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled, "The explanation was cancelled.");
                        orderWarnings.Add(warning);
                    }
                    break;
                case WarmGenerateResult.Rejected rejected:
                    firstRejection ??= new Refusal(RefusalCodes.ExplainFormsParserRefused, FailureReason.Refused,
                        $"PanGloss refused the generate request ({rejected.Code}): {rejected.Message}",
                        new Dictionary<string, string> { ["parserCode"] = rejected.Code });
                    skipped.Add(new FormsExplainSkipped(ReadingOf(context),
                        $"PanGloss refused it ({rejected.Code}): {rejected.Message}"));
                    break;
                case WarmGenerateResult.Unsupported unsupported:
                    return Refuse(RefusalCodes.ExplainFormsParserUnsupported, FailureReason.Refused,
                        $"The installed PanGloss ({generator.ParserVersion}) cannot generate forms with a rule trace: " +
                        $"{unsupported.Detail}. Motif needs {PanGlossInterfaceVersions.ServeGenerateNeeded}.",
                        new Dictionary<string, string>
                        {
                            ["parserVersion"] = generator.ParserVersion,
                            ["needed"] = PanGlossInterfaceVersions.ServeGenerateNeeded,
                        });
                case WarmGenerateResult.Cancelled:
                    return Refuse(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled, "The explanation was cancelled.");
                case WarmGenerateResult.Failed failed:
                    return failed.Code switch
                    {
                        "serve-unsupported" => Refuse(RefusalCodes.ExplainFormsParserUnsupported, FailureReason.Refused,
                            $"The installed PanGloss ({generator.ParserVersion}) has no resident serve mode Motif can generate through. " +
                            $"Motif needs {PanGlossInterfaceVersions.ServeGenerateNeeded}.",
                            new Dictionary<string, string>
                            {
                                ["parserVersion"] = generator.ParserVersion,
                                ["needed"] = PanGlossInterfaceVersions.ServeGenerateNeeded,
                            }),
                        "parser-unavailable" => CommandOutcome<FormsExplainResponse>.Refused(new Refusal(
                            RefusalCodes.WordTraceParserUnavailable, FailureReason.Refused, failed.Message,
                            ParserNotFoundFact.Mark(null, true))),
                        _ => Refuse(RefusalCodes.ExplainFormsUnfinished, FailureReason.Refused,
                            $"The resident PanGloss did not answer ({failed.Code}): {failed.Message}",
                            new Dictionary<string, string> { ["parserCode"] = failed.Code }),
                    };
            }
        }
        if (contexts.Count == 0 && firstRejection is not null)
            return CommandOutcome<FormsExplainResponse>.Refused(firstRejection);
        // A context PanGloss rejected has no forms in the result, so the result cannot claim to be everything.
        var anyRejected = firstRejection is not null;
        var complete = contexts.All(context => context.Complete) && !anyRejected;
        return CommandOutcome<FormsExplainResponse>.Success(new FormsExplainResponse(
            FormsExplainSchema.Id, plan.Morpheme, plan.Word, contexts, complete,
            anyRejected ? ContextRejected
                : contexts.Select(context => context.StopReason).FirstOrDefault(reason => reason is not null),
            grammarHash, generator.ParserVersion, tracedAgainst, skipped.Count == 0 ? null : skipped,
            WarningsOf(generator.VersionWarning, orderWarnings)));
    }

    private static IReadOnlyList<string>? WarningsOf(string? versionWarning, List<string> orderWarnings)
    {
        var all = new List<string>();
        if (versionWarning is not null) all.Add(versionWarning);
        all.AddRange(orderWarnings);
        return all.Count == 0 ? null : all;
    }

    /// <summary>Names the order a no-surface analysis used and what the other order gave.</summary>
    private static (string Warning, bool Cancelled) EmptyOrderWarning(IFormsGenerator generator, FormsContextPlan context,
        int wordTimeoutMs, long? maxWork, bool skipProbe, CancellationToken cancellationToken)
    {
        var order = string.Join(" ", context.Morphemes.Skip(1).Select(morpheme => morpheme.Form ?? morpheme.Id));
        var head = $"[{ReadingOf(context)}] generated no surface, listed outermost-applied first as: {(order.Length == 0 ? "(root only)" : order)}.";
        if (context.Alternate is not { } other)
            return (head + " The parse names prefixes and suffixes in no open interleaving, so only this order was tried.", false);
        var alternate = string.Join(" ", other.Skip(1).Select(morpheme => morpheme.Form ?? morpheme.Id));
        var open = " The parse does not say how its prefixes and suffixes interleave;";
        if (skipProbe)
            return (head + open + $" the other order ({alternate}) was not checked because the run was cancelled or stopped early.", false);
        var probe = new ServeGenerateRequest(other[0].ToRequest(), other.Skip(1).Select(morpheme => morpheme.ToRequest()).ToArray(),
            MaxWork: maxWork, WordTimeoutMs: wordTimeoutMs);
        var answer = generator.GenerateAsync(probe, cancellationToken).GetAwaiter().GetResult();
        var unchecked_ = head + open + $" the other order ({alternate}) was not checked:";
        switch (answer)
        {
            case WarmGenerateResult.Cancelled:
                return ("", true);
            case WarmGenerateResult.Completed completed:
                if (!FormsExplainProjection.TryProject(completed.Json, other, out var projected, out var error))
                    return (unchecked_ + $" PanGloss's reply to that probe was malformed ({error}).", false);
                if (projected!.Surfaces.Count > 0)
                    return (head + open + $" listing them as {alternate} generates " +
                            string.Join(", ", projected.Surfaces.Select(surface => surface.Surface).Distinct(StringComparer.Ordinal)) +
                            ". That order was not used.", false);
                return projected.Complete
                    ? (head + open + $" the other order ({alternate}) did not generate either.", false)
                    : (unchecked_ + $" that probe stopped early ({projected.StopReason ?? "unknown"}) before finding a surface.", false);
            case WarmGenerateResult.Rejected rejected:
                return (unchecked_ + $" PanGloss refused that probe ({rejected.Code}): {rejected.Message}", false);
            case WarmGenerateResult.Unsupported unsupported:
                return (unchecked_ + $" PanGloss cannot run that probe: {unsupported.Detail}.", false);
            case WarmGenerateResult.Failed failed:
                return (unchecked_ + $" the probe failed ({failed.Code}): {failed.Message}", false);
            default:
                return (unchecked_ + " the probe gave no answer.", false);
        }
    }

    private static string ReadingOf(FormsContextPlan context) =>
        string.Join(' ', context.Morphemes.Select(morpheme => morpheme.Form ?? morpheme.Id));

    private static CommandOutcome<FormsExplainResponse>? Check(FormsExplainRequest request)
    {
        var hasMorpheme = !string.IsNullOrWhiteSpace(request.Morpheme);
        var hasWord = !string.IsNullOrWhiteSpace(request.Word);
        if (hasMorpheme == hasWord)
            return Invalid("Name one root morpheme, or one word with --word, not both and not neither.");
        if (hasWord)
        {
            if (request.With is { Count: > 0 })
                return Invalid("--with names morphemes to add to a root; it cannot be combined with --word, which explains the word's own analyses.");
            var word = request.Word!;
            if (word.EnumerateRunes().Count() > MaxWordScalars || word.StartsWith('-') || word.Any(char.IsWhiteSpace))
                return Invalid($"Give one word of 1 to {MaxWordScalars} characters, with no spaces and not starting with '-'.");
        }
        if (request.With is { } with && with.Count + 1 > FormsMorphemeResolver.MaxMorphemes)
            return Invalid($"Name at most {FormsMorphemeResolver.MaxMorphemes - 1} morphemes with --with.");
        if (request.With?.Any(string.IsNullOrWhiteSpace) == true)
            return Invalid("A --with morpheme is empty.");
        if (request.TimeoutMs is { } timeout && timeout is < 1 or > MaxTimeoutMs)
            return Invalid($"--timeout-ms is 1 through {MaxTimeoutMs} milliseconds.");
        if (request.MaxWork is < 1)
            return Invalid("--max-work must be at least 1.");
        if (ProposalOf(request.At) is { } proposal && !CanonicalId.TryParse(proposal, out _))
            return Invalid($"'{request.At}' is neither 'baseline' nor a Proposal id.");
        return null;
    }

    private static string? ProposalOf(string? at) =>
        string.IsNullOrWhiteSpace(at) || at == "baseline" ? null : at;

    private static CommandOutcome<FormsExplainResponse> Invalid(string message) =>
        Refuse(RefusalCodes.ExplainMorphemeInvalid, FailureReason.InvalidArgument, message);

    private static CommandOutcome<FormsExplainResponse> Refuse(
        string code, FailureReason reason, string message, IReadOnlyDictionary<string, string>? facts = null) =>
        CommandOutcome<FormsExplainResponse>.Refused(new Refusal(code, reason, message, facts));
}
