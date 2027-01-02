using SIL.Motif.Contract.Ids;
using System.Diagnostics;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads Grammar Guide from the current Baseline, never from the live project.</summary>
public static class GdrQuery
{
    private static readonly GdrStyleCatalogCache StyleCatalogs = new();

    private static Refusal? ValidateAt(string? at, out string? proposalId)
    {
        proposalId = string.IsNullOrWhiteSpace(at) || at == "baseline" ? null : at;
        if (at is not null && string.IsNullOrWhiteSpace(at))
            return new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument, "--at cannot be empty; give 'baseline' or a Proposal id.");
        if (proposalId is not null && !CanonicalId.TryParse(proposalId, out _))
            return new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument, $"'{at}' is neither 'baseline' nor a Proposal id.");
        return null;
    }

    /// <summary>
    /// Lists the records one page at a time: as many as fit the read budget, or <c>limit</c> of them from <c>cursor</c>, with the total and
    /// the next step; <c>out</c> writes them all. With no Baseline the list is empty and says so.
    /// </summary>
    public static CommandOutcome<GdrListResponse> List(GdrListRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var whole = ReadList(request, stored: true);
        if (!whole.Succeeded) return whole;
        var all = whole.Value!;
        return ReadPaging.Page(all, all.Records.Count, request.Limit, request.Cursor, request.Out, request.Force, request.ProjectPath, actor,
            (page, offset, rows) => page.Window(offset, rows), (page, step) => page.WithNextStep(step),
            (page, receipt) => page with { Out = receipt }, request.NextStep);
    }

    /// <summary>Reads one record's Discussion a page of paragraphs at a time, with the section's title, abstract, styles and writing systems on every page.</summary>
    public static CommandOutcome<GdrShowResponse> Show(GdrShowRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var whole = ShowForPrinting(request);
        if (!whole.Succeeded) return whole;
        var all = whole.Value!;
        return ReadPaging.Page(all, all.Discussion.Count, request.Limit, request.Cursor, request.Out, request.Force, request.ProjectPath, actor,
            (page, offset, rows) => page.Window(offset, rows), (page, step) => page.WithNextStep(step),
            (page, receipt) => page with { Out = receipt }, request.NextStep);
    }

    /// <summary>
    /// The whole section as FieldWorks Markdown, which <c>guide edit</c> takes back. It prints only when it fits the read budget; over it, or
    /// with <c>out</c>, the whole document goes to the file and the answer is a receipt that names the round trip.
    /// </summary>
    public static CommandOutcome<string> ShowMarkdown(GdrShowRequest request, string projectName, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var shown = ShowForPrinting(request with { Limit = null, Cursor = null });
        if (!shown.Succeeded) return CommandOutcome<string>.Refused(shown.Refusal!);
        var text = new SIL.Motif.Host.Gdr.GdrMarkdownView(shown.Value!, projectName).Text;
        var abbreviation = shown.Value!.Record.Abbreviation;
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
        var budget = SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (request.Out is null)
            return bytes.Length <= budget
                ? CommandOutcome<string>.Success(text)
                : CommandOutcome<string>.Refused(new Refusal(RefusalCodes.GdrShowOverBudget, FailureReason.Refused,
                    $"{abbreviation} as Markdown is {bytes.Length:N0} bytes, over the {budget:N0}-byte read budget. " +
                    $"Write it to a file with --out <file> (MCP: out), edit the file, then stage it with guide edit {abbreviation} --from-file <file> (MCP: motif_guide_edit with its text as markdown).",
                    new Dictionary<string, string>
                    {
                        ["section"] = abbreviation, ["bytes"] = bytes.Length.ToString(invariant), ["budgetBytes"] = budget.ToString(invariant),
                    }));
        if (request.Out is "true" or "")
            return CommandOutcome<string>.Refused(OutUnwritable("--out needs a file path.", request.Out));
        var full = MachineScope.FullPath(request.Out);
        if (File.Exists(full) && !request.Force)
            return CommandOutcome<string>.Refused(OutUnwritable($"--out '{full}' exists. Pass --force to replace it.", full));
        try
        {
            if (OutFileGuard.WriteFile(request.Out, bytes, request.Force, request.ProjectPath, actor) is { } refused) return CommandOutcome<string>.Refused(refused);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return CommandOutcome<string>.Refused(OutUnwritable($"--out '{request.Out}' could not be written: {exception.Message}", request.Out));
        }
        return CommandOutcome<string>.Success($"Wrote {abbreviation} to {full} (sha256:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))}). " +
            $"Edit it, then stage it with: guide edit {abbreviation} --from-file {full}" + Environment.NewLine);

        static Refusal OutUnwritable(string message, string path) =>
            new(RefusalCodes.GdrShowOutUnwritable, FailureReason.InvalidArgument, message, new Dictionary<string, string> { ["out"] = path });
    }

    /// <summary>Lists every record, for the callers that edit the Guide or draw it whole; with no Baseline the list is empty and says so.</summary>
    public static CommandOutcome<GdrListResponse> ListWhole(GdrListRequest request) => ReadList(request, stored: false);

    private static GdrListResponse NotRead() => new(false, [])
    {
        Reason = BaselineAdvice.Missing("No Baseline yet, so the Grammar Guide was not read.", ""),
    };

    // Only what prints reads the Baseline's stored file; what edits the Guide reads the project.
    private static CommandOutcome<GdrListResponse> ReadList(GdrListRequest request, bool stored)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            request.ExpectedBaseline is not null ? BaselineChanged<GdrListResponse>() : CommandOutcome<GdrListResponse>.Success(NotRead()),
            (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (request.ExpectedBaseline is { } expected && expected != baseline?.Token) return BaselineChanged<GdrListResponse>();
            if (baseline is null) return CommandOutcome<GdrListResponse>.Success(NotRead());
            if (!File.Exists(baseline.FwDataPath)) return BaselineUnavailable<GdrListResponse>();
            var projectName = Path.GetFileNameWithoutExtension(request.ProjectPath);
            if (stored && GuideReadFile.TryList(baseline.FwDataPath, projectName) is { } kept)
                return CommandOutcome<GdrListResponse>.Success(kept with { Baseline = baseline.Token, IsStale = IsStale(project, baseline) });
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            try
            {
                var listed = new GdrListResponse(true, GdrReader.List(reader.Cache))
                {
                    Baseline = baseline.Token,
                    IsStale = IsStale(project, baseline),
                    UsesOldListName = GdrReader.UsesOldListName(reader.Cache),
                    Warnings = GdrReader.ListWarnings(reader.Cache),
                };
                if (stored) GuideReadFile.TryWrite(baseline.FwDataPath, projectName, reader.Cache, StyleCatalogs.For(baseline.FwDataPath, baseline.Token));
                return CommandOutcome<GdrListResponse>.Success(listed);
            }
            catch (GdrRefusalException refused)
            {
                return CommandOutcome<GdrListResponse>.Refused(refused.Refusal);
            }
        });
    }

    /// <summary>
    /// Checks the Grammar Guide against the grammar in the current Baseline (ADR 0005): rules and affix processes
    /// without a section, links to deleted objects, and examples that no longer parse as their section says, read from the
    /// Trial and Assessment rows already stored. It parses nothing. The warning count is what the loop's completion test reads.
    /// </summary>
    public static CommandOutcome<GdrCheckResponse> Check(GdrCheckRequest request, Actor actor, string? parserPath = null) =>
        Check(request, actor, parserPath, null);

    internal static CommandOutcome<GdrCheckResponse> Check(GdrCheckRequest request, Actor actor, string? parserPath, ProposalAfterGrammar.TrialCopyLookup? afterLookup) =>
        Check(request, actor, parserPath, afterLookup, null);

    internal static CommandOutcome<GdrCheckResponse> Check(GdrCheckRequest request, Actor actor, string? parserPath,
        ProposalAfterGrammar.TrialCopyLookup? afterLookup,
        Func<string, IReadOnlyList<string>, TimeSpan, IReadOnlyDictionary<string, GdrExampleReading>>? scratchParse)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.Check(request.Approved, request.ProjectPath, actor, argument: "approved") is { } approvedRefused)
            return CommandOutcome<GdrCheckResponse>.Refused(approvedRefused);
        if (ReadFileGuard.Check(request.File, request.ProjectPath, actor, argument: "file") is { } fileRefused)
            return CommandOutcome<GdrCheckResponse>.Refused(fileRefused);
        if (request.Wording) return WordingScan(request);
        if (request.File is not null || request.Allow is not null)
            return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument, "--file and --allow go with --wording."));
        ProposalAfterGrammar? after = null;
        try { return CheckAt(request, actor, parserPath, afterLookup, scratchParse, a => after = a); }
        finally { after?.Dispose(); }
    }

    private static GdrCheckResponse NothingChecked() => new(false, null, [], [], new GdrSyncCounts(0, 0, 0, 0, 0, []))
    {
        NotMeasured = [new GdrNotMeasured("Nothing was checked: this project has no Baseline.", BaselineAdvice.CaptureCommand)],
    };

    /// <summary>Reports the don't-use hits of every section, or of one Markdown file, and blocks nothing.</summary>
    private static CommandOutcome<GdrCheckResponse> WordingScan(GdrCheckRequest request)
    {
        if (request.Claims || request.At is not null || request.Approved is not null || request.BuildIndex || request.Limit is not null ||
            request.Cursor is not null || request.Out is not null || request.Force)
            return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument,
                "--wording stands alone: use it only with --file and --allow."));
        var allowed = GuideWording.GlossaryAllowlist(request.ProjectPath).Concat(request.Allow ?? []).ToArray();
        var found = new List<(string Section, GuideWordingHit Hit)>();
        int scanned;
        if (request.File is { } file)
        {
            if (!System.IO.File.Exists(file))
                return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument,
                    $"--file '{file}' does not exist."));
            string text;
            try { text = System.IO.File.ReadAllText(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument,
                    $"--file '{file}' could not be read: {exception.Message}"));
            }
            found.AddRange(GuideWording.Scan(text, allowed).Select(hit => (Path.GetFileName(file), hit)));
            scanned = 1;
        }
        else
        {
            var list = ListWhole(new GdrListRequest(request.ProjectPath));
            if (!list.Succeeded) return CommandOutcome<GdrCheckResponse>.Refused(list.Refusal!);
            if (!list.Value!.HasBaseline)
                return CommandOutcome<GdrCheckResponse>.Success(NothingChecked());
            var project = Path.GetFileNameWithoutExtension(request.ProjectPath);
            foreach (var record in list.Value.Records)
            {
                found.AddRange(GuideWording.Scan(record.Title, allowed).Select(hit => (record.Abbreviation, hit with { Line = 0 })));
                var shown = ShowWhole(new GdrShowRequest(request.ProjectPath, record.Id));
                if (!shown.Succeeded) return CommandOutcome<GdrCheckResponse>.Refused(shown.Refusal!);
                found.AddRange(GuideWording.Scan(new SIL.Motif.Host.Gdr.GdrMarkdownView(shown.Value!, project).Text, allowed)
                    .Select(hit => (record.Abbreviation, hit)));
            }
            scanned = list.Value.Records.Count;
        }
        var hits = found.GroupBy(item => (item.Section, item.Hit.RuleId, item.Hit.Text))
            .Select(group => new GdrWordingHit(group.Key.RuleId, group.Key.Text, group.Key.Section, group.First().Hit.Line, group.Count(),
                group.First().Hit.Reason, group.First().Hit.Instead, group.First().Hit.Severity))
            .OrderBy(hit => hit.Severity == GuideWording.Refuse ? 0 : 1).ToArray();
        var wording = new GdrWordingScan(scanned, hits.Length, hits.Take(GdrWordingScan.Shown).ToArray(), Math.Max(0, hits.Length - GdrWordingScan.Shown));
        return CommandOutcome<GdrCheckResponse>.Success(new GdrCheckResponse(true, null, [], [], new GdrSyncCounts(0, scanned, 0, 0, 0, []))
        {
            Wording = wording,
            NotMeasured = [new GdrNotMeasured("A wording scan does not compare the Guide with the grammar.", "motif guide check --project <fwdata>")],
        });
    }

    private static CommandOutcome<GdrCheckResponse> CheckAt(GdrCheckRequest request, Actor actor, string? parserPath, ProposalAfterGrammar.TrialCopyLookup? afterLookup,
        Func<string, IReadOnlyList<string>, TimeSpan, IReadOnlyDictionary<string, GdrExampleReading>>? scratchParse,
        Action<ProposalAfterGrammar> keep)
    {
        IReadOnlyList<GdrQueryBlockSource>? sources = null;
        IReadOnlyList<GdrSavedTableSource>? savedTables = null;
        IReadOnlyList<GdrClaimSource>? claimSources = null;
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectApproved = null;
        IReadOnlyList<(string Gdr, string Title)> recordKeys = [];
        IReadOnlyList<(string Gdr, Guid Id, int Decisions)> decisionRows = [];
        IReadOnlyList<(string Draft, string Gdr)> stagedDiscussions = [];
        GdrSyncPlan? proposalPlan = null;
        string? projectFullPath = null;
        string? scratchFailure = null;
        var proposalStoredReadings = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        string? atGrammar = null, atLabel = null;
        string? proposalId = null;
        if (!request.Claims && (request.Limit is not null || request.Cursor is not null || request.Out is not null || request.Force))
            return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument, "--limit, --cursor, --out and --force go with --claims."));
        if (request.Force && request.Out is null)
            return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument, "--force goes with --out."));
        if (ReadPaging.Offset(request.Cursor, out _) is { } badCursor) return CommandOutcome<GdrCheckResponse>.Refused(badCursor);
        if (request.Limit is { } asked && !ResultPaging.IsValid(0, asked))
            return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, $"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        if (request.At is not null && ValidateAt(request.At, out proposalId) is { } badAt)
            return CommandOutcome<GdrCheckResponse>.Refused(badAt);
        var read = ProjectStoreCommand.ReadExisting(request.ProjectPath,
            request.ExpectedBaseline is not null ? BaselineChanged<GdrCheckResponse>() : CommandOutcome<GdrCheckResponse>.Success(NothingChecked()),
            (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (request.ExpectedBaseline is { } expected && expected != baseline?.Token) return BaselineChanged<GdrCheckResponse>();
            if (baseline is null)
                return CommandOutcome<GdrCheckResponse>.Success(NothingChecked());
            if (!File.Exists(baseline.FwDataPath)) return BaselineUnavailable<GdrCheckResponse>();
            var clock = Stopwatch.StartNew();
            var readPath = baseline.FwDataPath;
            projectFullPath = project.FullFwDataPath;
            ProposalAfterGrammar? afterGrammar = null;
            if (request.At is not null)
            {
                if (proposalId is not null)
                {
                    var traced = afterLookup is null ? ProposalAfterGrammar.Resolve(database, project, baseline, proposalId, CancellationToken.None)
                        : ProposalAfterGrammar.Resolve(database, baseline, project, proposalId, afterLookup, CancellationToken.None);
                    if (!traced.Succeeded) return CommandOutcome<GdrCheckResponse>.Refused(traced.Refusal!);
                    afterGrammar = traced.Value!;
                    keep(afterGrammar);
                    readPath = afterGrammar.FwDataPath;
                    atLabel = $"{afterGrammar.TracedAgainst} ({afterGrammar.BuiltFrom})";
                }
                else atLabel = "baseline";
                atGrammar = readPath;
            }
            using var reader = BaselineReadCache.Open(readPath);
            var loaded = clock.ElapsedMilliseconds;
            try
            {
                clock.Restart();
                var plan = GdrSyncChecker.ReadFull(reader.Cache, proposalId is null ? database : null);
                var effectiveParser = parserPath is not null && File.Exists(parserPath)
                    ? EffectiveParserKey.ForProject(project.FullFwDataPath, parserPath) : null;
                GdrCheckResponse checkedResponse;
                if (proposalId is null)
                {
                    checkedResponse = plan.Judge(new GdrExampleEvidenceRepository(database, baseline.Token, effectiveParser));
                }
                else
                {
                    // Read only a current Trial of this Proposal; judge after the store closes.
                    proposalPlan = plan;
                    if (afterGrammar is { TrialJobId: not null, ProposalId: { } normalizedProposal, IntentDigest: { } intentDigest })
                    {
                        var proposalEvidence = GdrExampleEvidenceRepository.ForProposal(
                            database, afterGrammar.Baseline, CanonicalId.Parse(normalizedProposal), intentDigest, effectiveParser);
                        foreach (var (ws, words) in plan.AskedByWritingSystem())
                            foreach (var (word, reading) in proposalEvidence.Read(words, ws))
                                proposalStoredReadings.TryAdd(word, reading);
                    }
                    checkedResponse = new GdrCheckResponse(true, null, [], [], new GdrSyncCounts(0, 0, 0, 0, 0, []));
                }
                sources = GdrSyncChecker.ReadQueryBlocks(reader.Cache);
                savedTables = GdrSavedTableReader.Read(reader.Cache);
                if (request.Claims)
                {
                    claimSources = GdrSyncChecker.ReadClaimBlocks(reader.Cache);
                    recordKeys = GdrSyncChecker.ReadRecordKeys(reader.Cache);
                    decisionRows = GdrSyncChecker.ReadDecisions(reader.Cache);
                    stagedDiscussions = GuideClaimCheck.StagedDiscussions(database, decisionRows);
                    if (request.Approved is null) projectApproved = ApprovedAnalysisKey.Words(ApprovedMorphologyReader.Read(reader.Cache));
                }
                return CommandOutcome<GdrCheckResponse>.Success(checkedResponse with
                {
                    Baseline = baseline.Token,
                    IsStale = IsStale(project, baseline),
                    Timing = new GdrSyncTiming(loaded, clock.ElapsedMilliseconds),
                });
            }
            catch (GdrRefusalException refused)
            {
                return CommandOutcome<GdrCheckResponse>.Refused(refused.Refusal);
            }
        });
        // The blocks run after the store is closed: a v1 line opens it again, and a slow block must not hold it.
        if (!read.Succeeded || read.Value is not { HasBaseline: true } response || sources is null) return read;
        var blockTimeout = TimeSpan.FromSeconds(Math.Max(1, request.BlockTimeoutSeconds));
        if (proposalPlan is not null)
        {
            var merged = new Dictionary<string, GdrExampleReading>(proposalStoredReadings, StringComparer.Ordinal);
            if (request.RunBlocks && atGrammar is not null)
            {
                var unmeasured = proposalPlan.UnmeasuredWords(new DictionaryExampleEvidence(merged));
                if (unmeasured.Count > 0)
                {
                    if (scratchParse is not null)
                    {
                        foreach (var (word, reading) in scratchParse(atGrammar, unmeasured, blockTimeout))
                            merged.TryAdd(word, reading);
                    }
                    else
                    {
                        var parsed = ParseExamplesOnGrammar(
                            projectFullPath ?? request.ProjectPath, atGrammar, unmeasured, blockTimeout, parserPath);
                        foreach (var (word, reading) in parsed.Readings)
                            merged.TryAdd(word, reading);
                        scratchFailure = parsed.FailureReason;
                    }
                }
            }
            response = proposalPlan.Judge(new DictionaryExampleEvidence(merged),
                unmeasuredSubject: "this Proposal's grammar", unmeasuredReason: scratchFailure) with
            {
                Baseline = response.Baseline,
                IsStale = response.IsStale,
                Timing = response.Timing,
            };
        }
        // A saved table is compared with its block's own run: no query runs twice, and --no-run and --timeout hold.
        var evidence = new Dictionary<string, GuideEvidenceResult>(StringComparer.Ordinal);
        var blocks = GdrQueryBlockCheck.Check(sources, request.ProjectPath, request.RunBlocks,
            blockTimeout, actor, parserPath, evidence, request.BuildIndex);
        Dictionary<string, GuideEvidenceResult> kept;
        lock (evidence) kept = new(evidence);
        var advice = request.RunBlocks && savedTables is { Count: > 0 }
            ? GdrSavedTableAdvice.Findings(savedTables, response.Baseline?.BundleDigest, table => kept.GetValueOrDefault(GdrQueryBlockCheck.EvidenceKey(table.Gdr, table.Query.Id)))
            : [];
        (IReadOnlyList<GdrClaimRun> Runs, IReadOnlyList<GdrSyncFinding> Findings)? claims = claimSources is null ? null : GuideClaimCheck.Check(claimSources, request.ProjectPath, request.RunBlocks,
            blockTimeout, actor, parserPath, request.Approved, request.BuildIndex, projectApproved, atGrammar);
        var findings = response.Findings.Concat(blocks.Findings).Concat(advice).Concat(claims?.Findings ?? (IReadOnlyList<GdrSyncFinding>)[]).ToArray();
        var inSync = GdrSyncChecker.InSync(findings);
        var notMeasured = GdrSyncChecker.NotMeasured(findings);
        if (scratchFailure is not null)
            notMeasured = [.. notMeasured, new GdrNotMeasured(
                $"Scratch parse of unmeasured example words failed: {scratchFailure}",
                "motif guide check --project <fwdata> --at <proposalId> --no-run")];
        // A skipped block adds no finding, so it is counted here: what was never run is not in sync.
        var skipped = blocks.Runs.Count(run => run.Status == GdrQueryBlockStatus.Skipped);
        if (skipped > 0)
        {
            if (inSync == true) inSync = null;
            notMeasured = [.. notMeasured, new GdrNotMeasured($"{skipped} query block(s) were not run (--no-run).",
                "motif guide check --project <fwdata>")];
        }
        var whole = response with { Findings = findings, InSync = inSync, NotMeasured = notMeasured, QueryBlocks = blocks.Runs, Claims = claims?.Runs, At = atLabel };
        if (claims is null) return CommandOutcome<GdrCheckResponse>.Success(whole);
        whole = whole with
        {
            Sections = GuideClaimCheck.Sections(recordKeys, claimSources!, claims.Value.Runs, findings, GuideClaimCheck.Decisions(request.ProjectPath, decisionRows, stagedDiscussions)),
            Remainder = request.RunBlocks ? GuideClaimCheck.Remainder(claimSources!, claims.Value.Runs, request.ProjectPath, blockTimeout, actor, parserPath, request.BuildIndex, atGrammar)
                : new GdrGuideRemainder(null, null, null, null, 0, claimSources!.Count, null, "not run (--no-run)"),
        };
        return PageCheck(whole, request.Limit, request.Cursor, request.Out, request.Force, request.ProjectPath, actor, request.NextStep);
    }

    /// <summary>One page of a claims check, its findings capped to their share of the read budget; refused, never cut, when the page is still over it.</summary>
    internal static CommandOutcome<GdrCheckResponse> PageCheck(GdrCheckResponse whole, int? limit, string? cursor, string? outPath, bool force, string? project, Actor actor, Func<string, string>? nextStep)
    {
        var paged = ReadPaging.Page(whole, whole.Sections!.Count, limit, cursor, outPath, force, project, actor,
            (all, offset, rows) => all.Window(offset, rows), (page, step) => page.WithNextStep(step),
            (page, receipt) => page with { Out = receipt }, nextStep,
            (all, offset, rows) => all.Window(offset, rows, capFindings: true));
        if (!paged.Succeeded) return paged;
        // Refuse an over-budget page (one section can be large; an explicit --limit skips the fit); never cut.
        var bytes = SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(paged.Value!);
        var budget = SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes;
        if (bytes <= budget) return paged;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        return CommandOutcome<GdrCheckResponse>.Refused(new Refusal(RefusalCodes.GdrCheckOverBudget, FailureReason.Refused,
            $"This page of the claims check is {bytes:N0} bytes, over the {budget:N0}-byte read budget. " +
            "Ask for fewer sections with a smaller --limit (MCP: limit), or write the whole check to a file with --out <file> (MCP: out).",
            new Dictionary<string, string>
            {
                ["bytes"] = bytes.ToString(invariant), ["budgetBytes"] = budget.ToString(invariant),
                ["sections"] = paged.Value!.Sections?.Count.ToString(invariant) ?? "0",
            }));
    }

    /// <summary>
    /// A section with the operations of the Draft it was laid over. <paramref name="StagedBase"/> is set only for a section
    /// the Draft itself adds: the section as its add alone creates it, which the section's own edits are made against.
    /// </summary>
    internal sealed record GdrShownWithOperations(GdrShowResponse Section, IReadOnlyList<OperationEnvelope> Operations,
        GdrShowResponse? StagedBase = null);

    private sealed record GdrStagedLookup(GdrShownWithOperations? Found);

    /// <summary>Reads one record's whole Discussion with the project's styles and writing systems and any others it uses.</summary>
    public static CommandOutcome<GdrShowResponse> ShowWhole(GdrShowRequest request)
    {
        var shown = ShowWithOperations(request);
        return shown.Succeeded ? CommandOutcome<GdrShowResponse>.Success(shown.Value!.Section) : CommandOutcome<GdrShowResponse>.Refused(shown.Refusal!);
    }

    /// <summary>
    /// A section as <see cref="ShowWhole(GdrShowRequest)"/> reads it, with the operations of the as-of Draft it was laid over (none without one).
    /// A section the as-of Draft adds is found there first, then the Baseline.
    /// </summary>
    internal static CommandOutcome<GdrShownWithOperations> ShowWithOperations(GdrShowRequest request, bool stored = false)
    {
        if (!string.IsNullOrWhiteSpace(request.AsOf) && !string.IsNullOrWhiteSpace(request.Id) &&
            ShowStaged(request) is { } staged)
            return CommandOutcome<GdrShownWithOperations>.Success(staged);
        var shown = Show(request, StyleCatalogs, stored);
        if (!shown.Succeeded) return CommandOutcome<GdrShownWithOperations>.Refused(shown.Refusal!);
        if (string.IsNullOrWhiteSpace(request.AsOf))
            return CommandOutcome<GdrShownWithOperations>.Success(new GdrShownWithOperations(shown.Value!, []));
        var asOf = request.AsOf.Trim();
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<GdrShownWithOperations>.Refused(NoBaseline<GdrShowResponse>(request.ProjectPath).Refusal!), (database, _) =>
        {
            var operations = ProposalCommands.OperationsOf(database, asOf);
            return operations.Succeeded
                ? CommandOutcome<GdrShownWithOperations>.Success(new GdrShownWithOperations(GdrAsOf.Apply(shown.Value!, operations.Value!), operations.Value!))
                : CommandOutcome<GdrShownWithOperations>.Refused(operations.Refusal!);
        });
    }

    internal sealed record BatchSections(
        IReadOnlyDictionary<string, GdrEditCommands.ResolvedSection> Found,
        IReadOnlyDictionary<string, Refusal> Refusals);

    /// <summary>
    /// Loads many Grammar Guide sections in a single project open and draft-operations read.
    /// Missing sections are omitted from both maps; per-id refusals are returned in <see cref="BatchSections.Refusals"/>;
    /// a missing Baseline or missing named Draft fails.
    /// </summary>
    internal static CommandOutcome<BatchSections> ResolveBatchSections(
        string projectPath, IReadOnlyCollection<string> ids, string? draft, Action? onProjectOpen = null)
    {
        var named = string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();
        var asOf = named ?? PendingChanges.DraftName;
        var distinct = ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        return ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<BatchSections>.Refused(NoBaseline<GdrShowResponse>(projectPath).Refusal!),
            (database, project) =>
        {
            var operationsRead = ProposalCommands.OperationsOf(database, asOf);
            if (!operationsRead.Succeeded && (named is not null || operationsRead.Refusal!.Code != "draft.not-found"))
                return CommandOutcome<BatchSections>.Refused(operationsRead.Refusal!);
            IReadOnlyList<OperationEnvelope> operations = operationsRead.Succeeded ? operationsRead.Value! : [];

            var resolved = new Dictionary<string, GdrEditCommands.ResolvedSection>(StringComparer.Ordinal);
            var refusals = new Dictionary<string, Refusal>(StringComparer.Ordinal);
            var remaining = new List<string>(distinct.Length);
            var projectName = Path.GetFileNameWithoutExtension(projectPath);

            // Sections added earlier in the target Draft live outside the Baseline.
            foreach (var id in distinct)
            {
                if (operations.Count > 0 && ProposalCommands.FindStagedGdrSection(operations, id) is { } create)
                {
                    var created = ProposalCommands.ReadStagedGdrSection(project, operations, create, projectName);
                    if (created is not null)
                    {
                        resolved[id] = new GdrEditCommands.ResolvedSection(created, GdrAsOf.Apply(created, operations), operations);
                        continue;
                    }
                }
                remaining.Add(id);
            }

            if (remaining.Count == 0)
                return CommandOutcome<BatchSections>.Success(new BatchSections(resolved, refusals));

            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return CommandOutcome<BatchSections>.Refused(NoBaseline<GdrShowResponse>(projectPath).Refusal!);
            if (!File.Exists(baseline.FwDataPath))
                return CommandOutcome<BatchSections>.Refused(BaselineUnavailable<GdrShowResponse>().Refusal!);

            onProjectOpen?.Invoke();
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var styleCatalog = StyleCatalogs.For(baseline.FwDataPath, baseline.Token);
            foreach (var id in remaining)
            {
                try
                {
                    var shown = GdrReader.Show(reader.Cache, id, projectName, styleCatalog);
                    if (shown is null) continue;
                    var withBaseline = shown with { Baseline = baseline.Token };
                    var current = operations.Count > 0 ? GdrAsOf.Apply(withBaseline, operations) : null;
                    resolved[id] = new GdrEditCommands.ResolvedSection(withBaseline, current, operations);
                }
                catch (GdrRefusalException refused)
                {
                    refusals[id] = refused.Refusal;
                }
            }
            return CommandOutcome<BatchSections>.Success(new BatchSections(resolved, refusals));
        });
    }

    private static CommandOutcome<GdrShowResponse> ShowForPrinting(GdrShowRequest request)
    {
        var shown = ShowWithOperations(request, stored: true);
        return shown.Succeeded ? CommandOutcome<GdrShowResponse>.Success(shown.Value!.Section) : CommandOutcome<GdrShowResponse>.Refused(shown.Refusal!);
    }

    // The section the as-of Draft adds, read from a scratch project; null when there is none.
    private static GdrShownWithOperations? ShowStaged(GdrShowRequest request)
    {
        var id = request.Id.Trim();
        var asOf = request.AsOf!.Trim();
        var looked = ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<GdrStagedLookup>.Success(new GdrStagedLookup(null)), (database, project) =>
        {
            var operations = ProposalCommands.OperationsOf(database, asOf);
            if (!operations.Succeeded || ProposalCommands.FindStagedGdrSection(operations.Value!, id) is not { } create)
                return CommandOutcome<GdrStagedLookup>.Success(new GdrStagedLookup(null));
            var created = ProposalCommands.ReadStagedGdrSection(project, operations.Value!, create,
                Path.GetFileNameWithoutExtension(request.ProjectPath));
            return CommandOutcome<GdrStagedLookup>.Success(new GdrStagedLookup(created is null ? null
                : new GdrShownWithOperations(GdrAsOf.Apply(created, operations.Value!), operations.Value!, created)));
        });
        return looked.Succeeded ? looked.Value!.Found : null;
    }

    internal static CommandOutcome<GdrShowResponse> Show(GdrShowRequest request, GdrStyleCatalogCache styleCatalogs, bool stored = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Id))
            return EmptyId<GdrShowResponse>();
        var id = request.Id.Trim();
        var absent = request.ExpectedBaseline is null ? NoBaseline<GdrShowResponse>(request.ProjectPath) : BaselineChanged<GdrShowResponse>();
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, absent, (connection, transaction, project) =>
        {
            var baseline = BaselineRepository.ReadCurrent(connection, transaction, ProjectWorkspaceKey.Compute(project));
            if (request.ExpectedBaseline is { } expected && expected != baseline?.Token) return BaselineChanged<GdrShowResponse>();
            if (baseline is null) return NoBaseline<GdrShowResponse>(request.ProjectPath);
            if (!File.Exists(baseline.FwDataPath)) return BaselineUnavailable<GdrShowResponse>();
            var projectName = Path.GetFileNameWithoutExtension(request.ProjectPath);
            if (stored && GuideReadFile.TryShow(baseline.FwDataPath, projectName, id) is { } kept)
                return CommandOutcome<GdrShowResponse>.Success(kept with { Baseline = baseline.Token, IsStale = IsStale(project, baseline) });
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            try
            {
                var styleCatalog = styleCatalogs.For(baseline.FwDataPath, baseline.Token);
                var shown = GdrReader.Show(reader.Cache, id, projectName, styleCatalog);
                if (stored && shown is not null) GuideReadFile.TryWrite(baseline.FwDataPath, projectName, reader.Cache, styleCatalog);
                return shown is null
                    ? NotFound<GdrShowResponse>(id)
                    : CommandOutcome<GdrShowResponse>.Success(shown with { Baseline = baseline.Token, IsStale = IsStale(project, baseline) });
            }
            catch (GdrRefusalException refused)
            {
                return CommandOutcome<GdrShowResponse>.Refused(refused.Refusal);
            }
        });
    }

    /// <summary>
    /// A link to the object at a project path, found in the current Baseline and naming the project and the FieldWorks
    /// tool that opens the object (<see cref="GdrReader.LinkToPath"/>).
    /// </summary>
    public static CommandOutcome<GdrPathLink> LinkToPath(GdrLinkToPathRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            request.ExpectedBaseline is not null ? BaselineChanged<GdrPathLink>() : NoBaseline<GdrPathLink>(request.ProjectPath),
            (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (request.ExpectedBaseline is { } expected && expected != baseline?.Token) return BaselineChanged<GdrPathLink>();
            if (baseline is null) return NoBaseline<GdrPathLink>(request.ProjectPath);
            if (!File.Exists(baseline.FwDataPath)) return BaselineUnavailable<GdrPathLink>();
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            try
            {
                var link = GdrReader.LinkToPath(reader.Cache, Path.GetFileNameWithoutExtension(request.ProjectPath), request.Path);
                return CommandOutcome<GdrPathLink>.Success(link with { Baseline = baseline.Token, IsStale = IsStale(project, baseline) });
            }
            catch (GdrRefusalException refused)
            {
                return CommandOutcome<GdrPathLink>.Refused(refused.Refusal);
            }
        });
    }

    /// <summary>
    /// For each of <paramref name="objects"/> the Baseline holds, the object a Guide link to it opens (<see cref="FieldWorksLinks.TargetFor"/>):
    /// an allomorph opens its entry and an inflection class its category, so a Guide link to that owner (as FieldWorks' own links take) also counts
    /// for the object. An object the
    /// Baseline lacks, or no FieldWorks tool lists, is absent from the result, as is every object when the project has no readable Baseline.
    /// </summary>
    internal static IReadOnlyDictionary<Guid, Guid> LinkTargets(string projectPath, IReadOnlyCollection<Guid> objects)
    {
        var read = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<GdrLinkTargets>.Success(new GdrLinkTargets(new Dictionary<Guid, Guid>())), (database, project) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (baseline is null || !File.Exists(baseline.FwDataPath)) return CommandOutcome<GdrLinkTargets>.Success(new GdrLinkTargets(new Dictionary<Guid, Guid>()));
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var found = new Dictionary<Guid, Guid>();
            foreach (var guid in objects)
                if (reader.Cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var item) &&
                    FieldWorksLinks.TargetFor(reader.Cache, item) is { } target)
                    found[guid] = target.ObjectId;
            return CommandOutcome<GdrLinkTargets>.Success(new GdrLinkTargets(found));
        });
        return read.Succeeded ? read.Value!.Targets : new Dictionary<Guid, Guid>();
    }

    private sealed record GdrLinkTargets(IReadOnlyDictionary<Guid, Guid> Targets);

    // Saved since the capture: the records shown may no longer be what FieldWorks holds.
    internal static bool IsStale(ProjectLocator project, BaselineRecord baseline) =>
        File.Exists(project.FullFwDataPath) &&
        new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero) > baseline.SourceLastWriteUtc;

    private sealed class DictionaryExampleEvidence(IReadOnlyDictionary<string, GdrExampleReading> readings) : IGdrExampleEvidence
    {
        public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem) =>
            words.Where(readings.ContainsKey).ToDictionary(word => word, word => readings[word], StringComparer.Ordinal);
    }

    internal static PanGlossInvoker CreateScratchExampleInvoker(string? parserPath, string projectPath) =>
        new PanGlossInvoker(parserPath).ForProject(projectPath);

    internal static (IReadOnlyDictionary<string, GdrExampleReading> Readings, string? FailureReason) ParseExamplesOnGrammar(
        string projectPath, string grammarPath, IReadOnlyList<string> words, TimeSpan timeout, string? parserPath,
        IPanGlossInvoker? invokerOverride = null)
    {
        var results = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        if (words.Count == 0) return (results, null);
        var folder = MachineScope.Scratch("motif-guide-examples", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var owned = invokerOverride is null ? CreateScratchExampleInvoker(parserPath, projectPath) : null;
            var invoker = invokerOverride ?? owned!;
            var batch = new PanGlossRequest.Batch(grammarPath, words, timeout)
            {
                CollectAnalyses = true,
                ScreenFirst = true,
                WorkDirectory = folder,
            };
            var outcome = invoker.RunAsync(batch, "guide-check-examples", CancellationToken.None).GetAwaiter().GetResult();
            if (outcome is PanGlossOutcome.Completed { ReadInPart: true })
                return (results, "pangloss could not read the project's writing systems.");
            if (outcome is not PanGlossOutcome.Completed)
                return (results, string.IsNullOrWhiteSpace(outcome.Message) ? outcome.GetType().Name : outcome.Message);
            var tsvPath = Path.Combine(folder, "out.tsv");
            if (!File.Exists(tsvPath))
                return (results, "pangloss completed without writing out.tsv.");
            var analysesPath = Path.Combine(folder, "analyses.jsonl");
            var morphologyByIndex = File.Exists(analysesPath)
                ? ParseMorphEvidence.ReadFile(analysesPath, words).ToDictionary(row => row.Index)
                : new Dictionary<int, ParseWordEvidence>();
            foreach (var row in BatchTsvParser.ReadFile(tsvPath))
            {
                var assessed = new AssessedWord(row.Word, row.Outcome.ToStoredOutcome(), [])
                {
                    Morphology = morphologyByIndex.GetValueOrDefault(row.Index),
                };
                if (GdrExampleEvidenceRepository.Reading("scratch", assessed) is { } reading)
                    results[row.Word] = reading;
            }
            return (results, null);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static CommandOutcome<T> BaselineChanged<T>() where T : class => CommandOutcome<T>.Refused(new Refusal(
        RefusalCodes.GdrBaselineChanged, FailureReason.Refused,
        "The Baseline changed before this record was read. Refresh and try again."));

    private static CommandOutcome<T> EmptyId<T>() where T : class => CommandOutcome<T>.Refused(new Refusal(
        RefusalCodes.GdrEmptyId, FailureReason.InvalidArgument, "Name a Grammar Guide section, for example GDR-1."));

    private static CommandOutcome<T> NotFound<T>(string id) where T : class => CommandOutcome<T>.Refused(new Refusal(
        RefusalCodes.GdrNotFound, FailureReason.NotFound, $"No Grammar Guide section is named '{id}'."));

    private static CommandOutcome<T> NoBaseline<T>(string projectPath) where T : class => CommandOutcome<T>.Refused(new Refusal(
        RefusalCodes.GdrNoBaseline, FailureReason.NotFound,
        BaselineAdvice.Missing("This project has no Baseline yet, so its Grammar Guide cannot be read.", projectPath)));

    private static CommandOutcome<T> BaselineUnavailable<T>() where T : class => CommandOutcome<T>.Refused(new Refusal(
        RefusalCodes.GdrBaselineUnavailable, FailureReason.StoreInconsistent,
        "The exact Baseline file is unavailable. Capture a new Baseline to read its Grammar Guide."));
}
