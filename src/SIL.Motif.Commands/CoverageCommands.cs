using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Corpus.Ledger;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands;

/// <summary>What <c>coverage</c> adds to a ledger: the live parse that states are measured from, and the project's standing word type dispositions.</summary>
internal sealed record MeasureInputs(LiveParse Live, IReadOnlyDictionary<string, StoreDisposition>? Dispositions);

/// <summary>What the ledger and the request ask the measurement to read: the fold, and the types whose produced Readings are compared.</summary>
internal sealed record MeasureNeeds(LedgerSidecar Sidecar, IReadOnlySet<string> NeedReadings);

/// <summary>
/// Word-type coverage over a lane ledger, its sidecar and a pinned frequency list: where every type stands and whether
/// the lane is Done. Each type's state is measured at the live grammar from the project's whole-corpus parse index
/// (<see cref="CoverageParse"/>); the ledger supplies expected readings and legacy claims, and the saved project supplies word dispositions, never parse state.
/// It writes nothing but the parse index cache it shares with the corpus queries. It is not the
/// <c>coverage</c> report kind, which measures the share of a scope's words the parser analysed.
/// </summary>
public static class CoverageCommands
{
    /// <summary>The most recurring Open types one response ranks.</summary>
    public const int MaxLimit = 200;

    /// <summary>The most mechanisms <c>open.byMechanism</c> lists; the rest are summed into <c>open.otherMechanisms</c>.</summary>
    public const int MechanismCap = 10;

    /// <summary>The fewest ranked rows kept before mechanisms give way.</summary>
    private const int FloorRows = 3;

    /// <summary>The frequency list formats a request may name.</summary>
    public static readonly IReadOnlyList<string> FrequencyFormats = ["tsv", "tsv-header", "json"];

    /// <summary>
    /// Measures the ledger's types against the frequency list at the live grammar: the parse index is loaded or built for the project's grammar,
    /// and the saved project's dispositions are applied. <paramref name="notice"/> hears before a slow index build starts.
    /// </summary>
    public static CommandOutcome<CoverageResponse> Coverage(CoverageRequest request, Actor actor, string? parserPath = null, Action<string>? notice = null,
        CancellationToken cancellationToken = default) =>
        Coverage(request, actor, parserPath, notice, cancellationToken, null, null, null);

    internal static CommandOutcome<CoverageResponse> Coverage(CoverageRequest request, Actor actor, string? parserPath, Action<string>? notice,
        CancellationToken cancellationToken, IRealizesIndexBuilder? indexBuilder, string? cacheRoot,
        Func<string, CommandOutcome<ResolvedCorpus>>? resolveCorpus,
        Func<CoverageRequest, CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?>>? readDispositions = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return Measure(request, actor, needs =>
        {
            var stored = (readDispositions ?? ReadStore)(request);
            if (!stored.Succeeded) return CommandOutcome<MeasureInputs>.Refused(stored.Refusal!);
            var live = CoverageParse.Load(request.FwDataPath, needs.Sidecar.Fold, needs.NeedReadings,
                () => indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, ParseReadLimits.For(request.FwDataPath, null, parserPath), request.FwDataPath),
                cacheRoot ?? RealizesParseIndexCache.DefaultRoot, notice ?? (_ => { }), cancellationToken, resolveCorpus);
            return live.Succeeded ? CommandOutcome<MeasureInputs>.Success(new(live.Value!, stored.Value))
                : CommandOutcome<MeasureInputs>.Refused(live.Refusal!);
        });
    }

    internal static CommandOutcome<CoverageResponse> Measure(CoverageRequest request, Actor actor,
        Func<MeasureNeeds, CommandOutcome<MeasureInputs>> store)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.Check(request.LedgerPath, request.FwDataPath, actor, argument: "ledger_path") is { } ledgerRefused)
            return CommandOutcome<CoverageResponse>.Refused(ledgerRefused);
        if (ReadFileGuard.Check(request.SidecarPath, request.FwDataPath, actor, argument: "sidecar_path") is { } sidecarRefused)
            return CommandOutcome<CoverageResponse>.Refused(sidecarRefused);
        if (ReadFileGuard.Check(request.FrequencyPath, request.FwDataPath, actor, argument: "frequency_path") is { } frequencyRefused)
            return CommandOutcome<CoverageResponse>.Refused(frequencyRefused);
        if (ReadFileGuard.CheckDirectory(request.AuditDirectory, request.FwDataPath, actor, argument: "audit_directory") is { } auditRefused)
            return CommandOutcome<CoverageResponse>.Refused(auditRefused);
        if (ReadFileGuard.Check(request.ProtectedSetPath, request.FwDataPath, actor, argument: "protected_set_path") is { } protectedRefused)
            return CommandOutcome<CoverageResponse>.Refused(protectedRefused);
        var measured = MeasureWhole(request, store);
        if (!measured.Succeeded) return measured;
        var widest = measured.Value!;
        // No limit and no file: fill the read budget, whatever the names and counts are, and say what was left out.
        if (request.Limit is null && request.Out is null)
        {
            var fitted = Fit(widest);
            var bytes = ReadBudget.EmittedBytes(fitted);
            return bytes <= ReadBudget.Bytes ? CommandOutcome<CoverageResponse>.Success(fitted)
                : CommandOutcome<CoverageResponse>.Refused(new Refusal(RefusalCodes.CoverageOverBudget, FailureReason.Refused,
                    $"The coverage answer takes {bytes} bytes with no ranked rows or mechanisms, over the {ReadBudget.Bytes}-byte read budget. Write it to a file with --out <file>.",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["bytes"] = bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["budgetBytes"] = ReadBudget.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    }));
        }
        return ReadWhole.Within(CommandOutcome<CoverageResponse>.Success(Shape(widest, request.Limit ?? MaxLimit, MechanismCap)), request.Out,
            request.Force, request.FwDataPath, actor, all => all.Open.Ranked.Count,
            (all, receipt) => all with { Open = all.Open with { Ranked = [] }, Out = receipt }, RefusalCodes.CoverageOverBudget,
            "coverage answer", "Repeat with a smaller --limit, or write it to a file with --out <file>.");
    }

    /// <summary>The rows and mechanisms that fit the read budget.</summary>
    private static CoverageResponse Fit(CoverageResponse widest)
    {
        var rowsAvailable = Math.Min(widest.Open.Ranked.Count, MaxLimit);
        var best = Shape(widest, 0, 0);
        for (var mechanisms = Math.Min(MechanismCap, widest.Open.ByMechanism.Count); mechanisms >= 0; mechanisms--)
        {
            var low = 0;
            var high = rowsAvailable;
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (ReadBudget.EmittedBytes(Shape(widest, middle, mechanisms)) <= ReadBudget.Bytes) low = middle;
                else high = middle - 1;
            }
            best = Shape(widest, low, mechanisms);
            if (low >= Math.Min(FloorRows, rowsAvailable)) break;
        }
        return best;
    }

    /// <summary>The answer cut to the given rows and heaviest mechanisms, the rest summed.</summary>
    private static CoverageResponse Shape(CoverageResponse widest, int rows, int mechanisms)
    {
        var open = widest.Open;
        var all = open.ByMechanism.ToArray();
        var kept = all.Take(mechanisms).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var rest = all.Skip(mechanisms).ToArray();
        var omitted = Math.Max(0, open.RankedTotal - Math.Min(rows, open.Ranked.Count));
        return widest with
        {
            Open = open with
            {
                ByMechanism = kept,
                Ranked = open.Ranked.Take(rows).ToArray(),
                OtherMechanisms = rest.Length == 0 ? null
                    : new CoverageMechanismCount(rest.Sum(item => item.Value.Types), rest.Sum(item => item.Value.Current), rest.Sum(item => item.Value.Stale)),
                RankedOmitted = omitted == 0 ? null : omitted,
                NextStep = omitted == 0 ? null
                    : $"{omitted} recurring Open types are not listed. Write the whole answer with --out <file>.",
            },
        };
    }

    private static CommandOutcome<CoverageResponse> MeasureWhole(CoverageRequest request,
        Func<MeasureNeeds, CommandOutcome<MeasureInputs>> store)
    {
        if (Problem(request) is { } problem) return Refuse(RefusalCodes.CoverageInvalidRequest, FailureReason.InvalidArgument, problem);
        try
        {
            if (Unreachable(request) is { } missing) return missing;
            var ledgerBytes = Read(request.LedgerPath, "ledger");
            var sidecarBytes = File.Exists(request.SidecarPath) ? Read(request.SidecarPath, "sidecar")
                : throw new LedgerRefusalException(LedgerRefusalCode.SidecarMissing, $"The sidecar '{request.SidecarPath}' does not exist.");
            var ledger = LedgerTsvReader.Read(ledgerBytes);
            var sidecar = LedgerSidecarReader.Read(sidecarBytes);
            LedgerSidecarReader.Validate(sidecar, ledger, LedgerSidecarReader.DeclaredString(sidecarBytes, "ledgerSha256"));
            var frequencyBytes = Read(request.FrequencyPath, "frequency list");
            var format = request.FrequencyFormat?.Trim().ToLowerInvariant() is { Length: > 0 } named ? named
                : request.FrequencyPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "tsv";
            var frequency = format == "json" ? FrequencyListReader.ReadWordCountJson(frequencyBytes, sidecar)
                : FrequencyListReader.ReadTsv(frequencyBytes, sidecar, hasHeader: format == "tsv-header");
            var needReadings = ledger.Rows.Where(row => row.ExpectedReadings.Count > 0).Select(row => LedgerJoiner.Key(row.Word))
                .Concat(DoneVerdict.ProtectedTypes(Existing(request.ProtectedSetPath))).ToHashSet(StringComparer.Ordinal);
            var stored = store(new(sidecar, needReadings));
            if (!stored.Succeeded) return CommandOutcome<CoverageResponse>.Refused(stored.Refusal!);
            var live = stored.Value!.Live;
            var expected = ledger.Rows.SelectMany(row => row.ExpectedReadings.Select(item => (LedgerJoiner.Key(row.Word), item.Canonical)))
                .Concat(DoneVerdict.ProtectedPairs(Existing(request.ProtectedSetPath))).ToArray();
            var (checks, setAside) = CoverageParse.SetAsideUnmatchedReadings(live.Checks, expected);
            live = live with { Checks = checks, ReadingTypesSetAside = setAside };
            var report = LedgerCoverage.Build(new(ledger, sidecar, frequency, live.Checks,
                LedgerSidecarReader.DeclaredString(sidecarBytes, "frequencySha256"),
                Existing(request.AuditDirectory), Existing(request.ProtectedSetPath),
                stored.Value.Dispositions, live.GrammarRevision));
            return CommandOutcome<CoverageResponse>.Success(Map(report, request, live));
        }
        catch (LedgerRefusalException refusal)
        {
            var (stage, path) = Stage(refusal.Code, request);
            var facts = refusal.Row is { } row
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["row"] = row.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                : null;
            return CommandOutcome<CoverageResponse>.Refused(new Refusal(CodeFor(refusal.Code), FailureReason.Refused,
                $"The {stage}{path}: {refusal.Message}{(refusal.Row is { } at ? $" (row {at})" : "")} Next: {Hint(refusal.Code)}", facts));
        }
        catch (FileUnreadableException unreadable)
        {
            return Refuse(RefusalCodes.CoverageFileUnreadable, FailureReason.NotFound, unreadable.Message);
        }
    }

    /// <summary>The registered refusal code a ledger refusal surfaces as.</summary>
    internal static string CodeFor(LedgerRefusalCode code) => code switch
    {
        LedgerRefusalCode.NotUtf8 => RefusalCodes.CoverageNotUtf8,
        LedgerRefusalCode.EmptyFile => RefusalCodes.CoverageEmptyFile,
        LedgerRefusalCode.BadHeader => RefusalCodes.CoverageBadHeader,
        LedgerRefusalCode.WrongFieldCount => RefusalCodes.CoverageWrongFieldCount,
        LedgerRefusalCode.EmptyWord => RefusalCodes.CoverageEmptyWord,
        LedgerRefusalCode.EmptyGrammarRevision => RefusalCodes.CoverageEmptyGrammarRevision,
        LedgerRefusalCode.BadTokens => RefusalCodes.CoverageBadTokens,
        LedgerRefusalCode.BadState => RefusalCodes.CoverageBadState,
        LedgerRefusalCode.BadExpectedReadings => RefusalCodes.CoverageBadExpectedReadings,
        LedgerRefusalCode.RowCountMismatch => RefusalCodes.CoverageRowCountMismatch,
        LedgerRefusalCode.TokenSumMismatch => RefusalCodes.CoverageTokenSumMismatch,
        LedgerRefusalCode.DigestMismatch => RefusalCodes.CoverageDigestMismatch,
        LedgerRefusalCode.SidecarMissing => RefusalCodes.CoverageSidecarMissing,
        LedgerRefusalCode.SidecarInvalidJson => RefusalCodes.CoverageSidecarInvalidJson,
        LedgerRefusalCode.SidecarDuplicateKey => RefusalCodes.CoverageSidecarDuplicateKey,
        LedgerRefusalCode.SidecarMissingKey => RefusalCodes.CoverageSidecarMissingKey,
        LedgerRefusalCode.SidecarInvalidValue => RefusalCodes.CoverageSidecarInvalidValue,
        LedgerRefusalCode.FrequencyMalformed => RefusalCodes.CoverageFrequencyMalformed,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "A ledger refusal code has no coverage refusal code."),
    };

    private static (string Stage, string Path) Stage(LedgerRefusalCode code, CoverageRequest request) => code switch
    {
        LedgerRefusalCode.SidecarMissing or LedgerRefusalCode.SidecarInvalidJson or LedgerRefusalCode.SidecarDuplicateKey
            or LedgerRefusalCode.SidecarMissingKey or LedgerRefusalCode.SidecarInvalidValue or LedgerRefusalCode.RowCountMismatch
            or LedgerRefusalCode.TokenSumMismatch or LedgerRefusalCode.DigestMismatch => ("sidecar", $" '{request.SidecarPath}'"),
        LedgerRefusalCode.FrequencyMalformed => ("frequency list", $" '{request.FrequencyPath}'"),
        _ => ("ledger", $" '{request.LedgerPath}'"),
    };

    private static string Hint(LedgerRefusalCode code) => code switch
    {
        LedgerRefusalCode.RowCountMismatch or LedgerRefusalCode.TokenSumMismatch or LedgerRefusalCode.DigestMismatch =>
            "regenerate the sidecar from this ledger, or pass the sidecar that was written with it.",
        LedgerRefusalCode.SidecarMissing or LedgerRefusalCode.SidecarInvalidJson or LedgerRefusalCode.SidecarDuplicateKey
            or LedgerRefusalCode.SidecarMissingKey or LedgerRefusalCode.SidecarInvalidValue =>
            "check the --sidecar path and its JSON keys, or regenerate the sidecar.",
        LedgerRefusalCode.FrequencyMalformed =>
            "check the frequency list is word<TAB>count (name --frequency-format tsv-header or json if it is not), then pass it again.",
        _ => "check the --ledger path and that the file is the eight-column ledger TSV, or regenerate the ledger.",
    };

    private static CommandOutcome<CoverageResponse>? Unreachable(CoverageRequest request)
    {
        if (Existing(request.AuditDirectory) is { } audit && !Directory.Exists(audit))
            return Refuse(RefusalCodes.CoverageFileUnreadable, FailureReason.NotFound,
                $"The audit directory '{audit}' does not exist. Next: correct --audit-dir, or leave it out to leave the Correct check unmeasured.");
        if (Existing(request.ProtectedSetPath) is { } protectedSet && !File.Exists(protectedSet))
            return Refuse(RefusalCodes.CoverageFileUnreadable, FailureReason.NotFound,
                $"The protected set '{protectedSet}' does not exist. Next: correct --protected, or leave it out to leave the Stable check unmeasured.");
        return null;
    }

    private static CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?> ReadStore(CoverageRequest request)
    {
        try
        {
            var located = ProjectStoreCommand.Locate(request.FwDataPath);
            var baseline = ProjectStoreCommand.ReadExisting(request.FwDataPath, CommandOutcome<BaselineRecord?>.Success(null),
                (database, project) => CommandOutcome<BaselineRecord?>.Success(
                    new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project)))).Value;
            var liveTicks = File.Exists(located.FullFwDataPath) ? File.GetLastWriteTimeUtc(located.FullFwDataPath).Ticks : 0L;
            var dispositions = ProjectReadCache.ReadCurrent(located, baseline, liveTicks,
                (cache, _) => ProjectDispositions.Read(cache));
            return CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?>.Success(
                dispositions.ToDictionary(pair => LedgerJoiner.Key(pair.Key),
                    pair => new StoreDisposition(LedgerJoiner.Key(pair.Key), pair.Value.Category, pair.Value.Evidence, pair.Value.Intended),
                    StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?>.Refused(
                new Refusal(RefusalCodes.CoverageFileUnreadable, FailureReason.NotFound,
                    $"The project's dispositions could not be read: {exception.Message}"));
        }
    }

    private static string? Problem(CoverageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.LedgerPath)) return "Name the ledger with --ledger <tsv>.";
        if (string.IsNullOrWhiteSpace(request.SidecarPath)) return "Name the ledger's sidecar with --sidecar <json>.";
        if (string.IsNullOrWhiteSpace(request.FrequencyPath)) return "Name the frequency list with --frequency <file>.";
        if (request.FrequencyFormat is { Length: > 0 } format && !FrequencyFormats.Contains(format.Trim().ToLowerInvariant()))
            return $"The frequency format must be one of: {string.Join(", ", FrequencyFormats)}.";
        return request.Limit is < 1 or > MaxLimit ? $"The limit must be from 1 to {MaxLimit}." : null;
    }

    private static string? Existing(string? path) => string.IsNullOrWhiteSpace(path) ? null : path;

    private static byte[] Read(string path, string what)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FileUnreadableException($"The {what} '{path}' cannot be read: {exception.Message}");
        }
    }

    private static CommandOutcome<CoverageResponse> Refuse(string code, FailureReason reason, string message) =>
        CommandOutcome<CoverageResponse>.Refused(new Refusal(code, reason, message));

    private static CoverageResponse Map(LedgerCoverageReport report, CoverageRequest request, LiveParse live)
    {
        static CoverageTally Tally(Tally tally) => new(tally.Types, tally.Tokens);
        static CoverageCurrentStale Split(CurrentStale split) => new(Tally(split.Current), Tally(split.Stale));
        CoverageCurrentStale State(ReportState state) => Split(report.ByState[state]);
        static CoverageDoneTest Test(DoneTest test) => new(test.Verdict.ToString().ToLowerInvariant(), test.Reasons, test.Counts);
        var stamp = report.Stamp;
        var done = report.Done;
        var ranked = report.RankedRecurringOpen;
        var mechanisms = report.OpenByMechanism
            .Select(item => KeyValuePair.Create(item.Key,
                new CoverageMechanismCount(item.Value.Total.Types, item.Value.Current.Types, item.Value.Stale.Types)))
            .OrderByDescending(item => item.Value.Types).ThenBy(item => item.Key, StringComparer.Ordinal).ToArray();
        var measured = new CoverageMeasured(live.GrammarRevision, live.IndexBuilt, live.IndexSeconds, live.WordsInIndex, live.WordsStopped,
            live.WordsFailed, report.Rows.Count(row => row.Check is null), live.ReadingTypesSetAside);
        return new CoverageResponse(1,
            new(stamp.GrammarRevision, stamp.LedgerSha256, stamp.FrequencySha256, stamp.TokenizerId), measured,
            new(done.Verdict.ToString().ToLowerInvariant(), Test(done.Accounted), Test(done.Correct), Test(done.Stable)),
            new(State(ReportState.Expected), State(ReportState.Unverified), State(ReportState.Disposition), State(ReportState.Open),
                State(ReportState.Lost), State(ReportState.Failed)),
            new(Tally(new(report.RecurringOpenCurrent.Types + report.RecurringOpenStale.Types,
                    report.RecurringOpenCurrent.Tokens + report.RecurringOpenStale.Tokens)),
                Tally(report.OpenSingletons),
                mechanisms.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
                ranked.Take(MaxLimit).Select(item => new CoverageRankedOpen(item.Key, item.Weight, item.Mechanism, item.Stale)).ToArray(),
                ranked.Count, mechanisms.Length, null),
            Ambiguity(report, live.GrammarRevision), Gold(report, live.GrammarRevision),
            request.Tokens ? report.OpenSingletonTokenShare : null) { ParseNote = live.Note };
    }

    private static CoverageShare Share(Tally part, Tally whole) => new(
        whole.Types == 0 ? null : (double)part.Types / whole.Types, whole.Tokens == 0 ? null : (double)part.Tokens / whole.Tokens);

    private static CoverageTally Of(Tally tally) => new(tally.Types, tally.Tokens);

    private static CoverageAmbiguity Ambiguity(LedgerCoverageReport report, string revision)
    {
        static CoverageAmbiguityCount Count(AmbiguityTally tally) => new(Of(tally.Parsed), Of(tally.Ambiguous), Of(tally.Single),
            Of(tally.Unmeasured), Share(tally.Ambiguous, tally.Parsed));
        var ambiguity = report.Ambiguity;
        return new(revision, "types the live parse analysed", Count(ambiguity.All), Count(ambiguity.Expected), Count(ambiguity.Unverified),
            Count(ambiguity.OtherStates));
    }

    private static CoverageGold Gold(LedgerCoverageReport report, string revision)
    {
        var gold = report.Gold;
        var set = new CoverageGoldSet(Of(gold.Total), Of(gold.Right), Of(gold.PartlyRight), Of(gold.WrongOnly), Of(gold.NotParsed), Of(gold.Unmeasured),
            Share(gold.Right, gold.Total), Share(gold.PartlyRight, gold.Total), Share(gold.WrongOnly, gold.Total), Share(gold.NotParsed, gold.Total),
            Share(gold.Unmeasured, gold.Total));
        var counts = report.Done.Correct.Counts;
        CoverageAuditAccuracy? audit = null;
        if (counts.TryGetValue("size", out var size) && size > 0)
        {
            double Ratio(string name) => (double)counts.GetValueOrDefault(name) / size;
            CoverageAuditTypes? types = null;
            if (counts.TryGetValue("typeSize", out var typeSize) && typeSize > 0)
            {
                double TypeRatio(string name) => (double)counts.GetValueOrDefault(name) / typeSize;
                types = new(typeSize, counts.GetValueOrDefault("typeRight"), counts.GetValueOrDefault("typePartlyRight"),
                    counts.GetValueOrDefault("typeWrongOnly"), counts.GetValueOrDefault("typeMiss"), counts.GetValueOrDefault("typeUnmeasured"),
                    TypeRatio("typeRight"), TypeRatio("typePartlyRight"), TypeRatio("typeWrongOnly"), TypeRatio("typeMiss"), TypeRatio("typeUnmeasured"));
            }
            audit = new(new(size, counts.GetValueOrDefault("right"), counts.GetValueOrDefault("partlyRight"), counts.GetValueOrDefault("wrongOnly"),
                counts.GetValueOrDefault("miss"), counts.GetValueOrDefault("unmeasured"), Ratio("right"), Ratio("partlyRight"), Ratio("wrongOnly"),
                Ratio("miss"), Ratio("unmeasured")), types, types is null ? "audit-sample-has-no-words" : null);
        }
        return new(revision, "ledger types with expected Readings", set, audit);
    }

    private sealed class FileUnreadableException(string message) : Exception(message);
}
