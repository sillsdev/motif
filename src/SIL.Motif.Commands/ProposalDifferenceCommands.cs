using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Compares a completed Trial's parses with the human decisions FieldWorks records, and reads the saved result.
/// </summary>
/// <remarks>
/// The comparison reads only stored evidence: two Coverage Assessments and the current Baseline's captured
/// decisions. It starts no parser and writes the whole result in one transaction.
/// </remarks>
public static class ProposalDifferenceCommands
{
    private const string NoStateName = "unavailable";

    // Built once: fresh options per word rebuilt the converter metadata every time.
    private static readonly JsonSerializerOptions Json = MotifJson.CreateOptions();

    /// <summary>Compares the Trial's before and after parses of one Text against human decisions and saves the result.</summary>
    public static CommandOutcome<ProposalDifferenceResponse> Produce(ProposalDifferenceProduceRequest request) =>
        Produce(request, ProposalDifferenceReferences.Human);

    /// <summary>
    /// Compares the Trial's before and after parses of one Text and saves the result. The reference is
    /// <c>human</c> (FieldWorks' recorded decisions) or <c>source-validated</c> (decisions a named non-human agent
    /// staged through Applied Proposals, never a person's). It is an argument, not a request field, so the default
    /// agent tool is unchanged.
    /// </summary>
    /// <param name="request">The Proposal, the Text and, optionally, one completed Trial.</param>
    /// <param name="reference">Which decisions the parses are compared with.</param>
    public static CommandOutcome<ProposalDifferenceResponse> Produce(ProposalDifferenceProduceRequest request,
        string reference) => Produce(request, reference, null, default);

    /// <summary>The same, told how far it has got and able to be cancelled.</summary>
    /// <param name="request">The Proposal, the Text and, optionally, one completed Trial.</param>
    /// <param name="reference">Which decisions the parses are compared with.</param>
    /// <param name="progress">Told how far the comparison has got; the CLI and MCP pass none.</param>
    /// <param name="cancellationToken">
    /// Stops the comparison; a cancelled run saves nothing and returns <c>difference.cancelled</c>.
    /// </param>
    public static CommandOutcome<ProposalDifferenceResponse> Produce(ProposalDifferenceProduceRequest request,
        string reference, IProgress<AssessmentProgress>? progress, CancellationToken cancellationToken) =>
        ProduceCore(request, reference, progress, cancellationToken);

    /// <summary>
    /// The window's Make Difference: against a person's decisions, replacing only the Proposal's saved Difference for
    /// the Text and that reference, so a Difference made against source-validated decisions is never touched.
    /// </summary>
    /// <param name="request">The Proposal, the Text and, optionally, one completed Trial.</param>
    /// <param name="progress">Told how far the comparison has got.</param>
    /// <param name="cancellationToken">Stops the comparison; a cancelled run saves nothing.</param>
    public static CommandOutcome<ProposalDifferenceResponse> Produce(ProposalDifferenceProduceRequest request,
        IProgress<AssessmentProgress>? progress, CancellationToken cancellationToken) =>
        ProduceCore(request, ProposalDifferenceReferences.Human, progress, cancellationToken);

    /// <summary>
    /// The same comparison as the surface reads it: the summary and the page of words that fills the 8 KB read budget (or exactly
    /// <see cref="ProposalDifferenceProduceRequest.Limit"/> words), each as a short row; with a word, that word's full detail.
    /// </summary>
    /// <param name="request">The Proposal, the Text, optionally one completed Trial and a page or a word.</param>
    /// <param name="reference">Which decisions the parses are compared with.</param>
    /// <param name="progress">Told how far the comparison has got; the CLI and MCP pass none.</param>
    /// <param name="cancellationToken">Stops the comparison; a cancelled run saves nothing.</param>
    public static CommandOutcome<ProposalDifferenceProduceResponse> ProduceRead(ProposalDifferenceProduceRequest request,
        string reference, IProgress<AssessmentProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var outcome = ProduceCore(request, reference, progress, cancellationToken, ResultPaging.MaxLimit);
        if (!outcome.Succeeded) return CommandOutcome<ProposalDifferenceProduceResponse>.Refused(outcome.Refusal!);
        var read = outcome.Value!;
        if (request.Word is not null && !request.Saved && read.WordDetailKept && read.Words.Count == 0)
            return CommandOutcome<ProposalDifferenceProduceResponse>.Refused(new Refusal(RefusalCodes.DifferenceWordNotFound,
                FailureReason.NotFound, "The Difference has no such word. Read it without a word to list its words.",
                new Dictionary<string, string> { ["word"] = request.Word }));
        return CommandOutcome<ProposalDifferenceProduceResponse>.Success(Page(read, request));
    }

    /// <summary>
    /// Turns one read of a saved Difference (up to 200 words from the cursor) into the page the surface answers: short rows that
    /// fill the 8 KB read budget, or exactly the limit given; with a word, that word's detail alone; with saved, the saved
    /// Differences. Every list that could outgrow the budget is cut with the count left out.
    /// </summary>
    public static ProposalDifferenceProduceResponse Page(ProposalDifferenceResponse read,
        ProposalDifferenceProduceRequest request)
    {
        var offset = Math.Max(0, request.CursorOffset());
        var stamp = read.Summary.DifferenceId;
        if (request.Saved) return SavedPage(read, request, offset, stamp);
        if (request.Word is not null) return WordPage(read, request, offset, stamp);
        var saved = read.Saved?.Take(ProposalDifferenceProduceResponse.MostSavedNamed).ToArray();
        var damaged = read.SavedDamaged?.Take(ProposalDifferenceProduceResponse.MostSavedNamed).ToArray();
        var unreadable = read.UnreadableEvidence?.Take(ProposalDifferenceProduceResponse.MostSavedNamed).ToArray();
        var savedLeft = Math.Max(0, read.SavedTotal - read.SavedUnreadable - (saved?.Length ?? 0));
        var rows = read.Words.Select(ProposalDifferenceWordRow.From).ToArray();
        ProposalDifferenceProduceResponse Cut(int count) => new(read.Summary, [.. rows.Take(count)], read.MatchingWords,
            ResultPaging.NextStampedCursor(offset, Math.Min(count, rows.Length), read.MatchingWords, stamp), read.WordDetailKept, null, null,
            unreadable, saved, read.SavedTotal, read.SavedUnreadable, damaged, read.WordDetailUnreadable,
            (read.UnreadableEvidence?.Count ?? 0) - (unreadable?.Length ?? 0),
            savedLeft > 0 ? SavedNextText(savedLeft) : null);
        // With no limit the page holds as many words as fit the 8 KB read budget; a limit given is exact.
        return request.Limit is { } asked ? Cut(asked) : ReadBudget.Fit(rows.Length, Cut, reserve: ReadBudget.EnvelopeReserve);
    }

    private static string SavedNextText(int left) =>
        $"{left} more saved Differences are not named; run difference produce again with saved (--saved) to list them all.";

    private static ProposalDifferenceProduceResponse SavedPage(ProposalDifferenceResponse read,
        ProposalDifferenceProduceRequest request, int offset, string stamp)
    {
        var all = read.Saved ?? [];
        var rest = all.Skip(offset).ToArray();
        ProposalDifferenceProduceResponse Cut(int count) => new(null, [], read.MatchingWords,
            ResultPaging.NextStampedCursor(offset, Math.Min(count, rest.Length), all.Count, stamp), read.WordDetailKept, null, null,
            null, [.. rest.Take(count)], read.SavedTotal, read.SavedUnreadable, offset == 0 ? read.SavedDamaged?.Take(ProposalDifferenceProduceResponse.MostSavedNamed).ToArray() : null,
            false);
        return request.Limit is { } asked ? Cut(asked) : ReadBudget.Fit(rest.Length, Cut, reserve: ReadBudget.EnvelopeReserve);
    }

    private static ProposalDifferenceProduceResponse WordPage(ProposalDifferenceResponse read,
        ProposalDifferenceProduceRequest request, int offset, string stamp)
    {
        var places = read.Occurrences?.Places ?? [];
        var listed = read.Occurrences?.PlacesListed ?? 0;
        ProposalDifferenceProduceResponse Build(RowCut cut, int count)
        {
            var detail = read.Words.FirstOrDefault();
            if (detail is not null)
                detail = detail with
                {
                    Facts = detail.Facts with
                    {
                        ObservedBefore = cut.List(detail.Facts.ObservedBefore, "observedBefore")!,
                        ObservedAfter = cut.List(detail.Facts.ObservedAfter, "observedAfter")!,
                        GainedIdentities = cut.List(detail.Facts.GainedIdentities, "gainedIdentities")!,
                        LostIdentities = cut.List(detail.Facts.LostIdentities, "lostIdentities")!,
                    },
                    Evidence = cut.List(detail.Evidence, "evidence"),
                };
            var page = read.Occurrences is null ? null
                : read.Occurrences with { Places = [.. places.Take(count)], NextCursor = ResultPaging.NextStampedCursor(offset, Math.Min(count, places.Count), listed, stamp) };
            return new ProposalDifferenceProduceResponse(null, [], read.MatchingWords, page?.NextCursor, read.WordDetailKept, detail, page,
                read.UnreadableEvidence?.Take(ProposalDifferenceProduceResponse.MostSavedNamed).ToArray(), null, read.SavedTotal, read.SavedUnreadable, null,
                read.WordDetailUnreadable, (read.UnreadableEvidence?.Count ?? 0) - Math.Min(ProposalDifferenceProduceResponse.MostSavedNamed, read.UnreadableEvidence?.Count ?? 0),
                null, cut.Left);
        }
        // The word's lists shrink until its detail and one place fit; its places then fill what is left.
        var kept = ReadBudget.KeepFor(ReadBudget.EnvelopeReserve, cut => Build(cut, Math.Min(1, places.Count)));
        return request.Limit is { } asked ? Build(new RowCut(kept), asked)
            : ReadBudget.Fit(places.Count, count => Build(new RowCut(kept), count), reserve: ReadBudget.EnvelopeReserve);
    }

    private static CommandOutcome<ProposalDifferenceResponse> ProduceCore(ProposalDifferenceProduceRequest request,
        string reference, IProgress<AssessmentProgress>? progress, CancellationToken cancellationToken, int window = 25)
    {
        ArgumentNullException.ThrowIfNull(request);
        var offset = request.CursorOffset();
        if (offset < 0 || request.Limit is < 1 or > ResultPaging.MaxLimit)
            return Refuse(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned and the limit between 1 and 200.");
        string? word = null;
        if (request.Word is not null)
        {
            var trimmed = request.Word.Trim();
            if (trimmed.Length == 0)
                return Refuse("difference.invalid-word", FailureReason.InvalidArgument,
                    "Give the word to show detail for, or leave the word out.");
            word = Nfd(trimmed);
        }
        if (request.Saved && word is not null)
            return Refuse("difference.invalid-word", FailureReason.InvalidArgument,
                "Ask for one word or for the saved Differences, not both.");
        var cursorDifference = request.CursorDifference();
        CommandOutcome<ProposalDifferenceResponse> Stale() => CommandOutcome<ProposalDifferenceResponse>.Refused(new Refusal(
            RefusalCodes.DifferenceSuperseded, FailureReason.Refused,
            "The cursor came from a Difference that has since been made again, so its place no longer names the same words. " +
            "Read again without the cursor.", new Dictionary<string, string> { ["supersededDifference"] = cursorDifference ?? "" }));
        CommandOutcome<ProposalDifferenceResponse> ReadBack(MotifDatabase database, string differenceId)
        {
            if (cursorDifference is not null && cursorDifference != differenceId) return Stale();
            var shown = Show(database, differenceId, new ProposalDifferenceFilter(false, null, null, null, null, word),
                word is null && !request.Saved ? offset : 0, word is null ? request.Saved ? 1 : request.Limit ?? window : 1,
                word is null ? null : new ProposalDifferenceOccurrenceRequest(word, offset, request.Limit ?? ResultPaging.MaxLimit),
                cancellationToken);
            return request.Saved && shown.Succeeded
                ? CommandOutcome<ProposalDifferenceResponse>.Success(shown.Value! with
                {
                    Saved = new ProposalDifferenceRepository(database).ListFor(request.ProposalId, int.MaxValue).Items,
                })
                : shown;
        }
        if (!IsReference(reference))
            return Refuse("difference.invalid-reference", FailureReason.InvalidArgument,
                "The reference is human or source-validated. To read a Proposal against both, produce a Difference " +
                "against each in turn; a Proposal keeps one Difference per Text and reference, so both are kept.");
        if (cancellationToken.IsCancellationRequested) return Cancelled();
        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            if (word is not null)
            {
                var resolved = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWord(database, project, word);
                if (!resolved.Succeeded) return CommandOutcome<ProposalDifferenceResponse>.Refused(resolved.Refusal!);
                word = Nfd(resolved.Value!);
            }
            if (!CanonicalId.TryParse(request.ProposalId, out _))
                return Refuse("difference.invalid-proposal", FailureReason.InvalidArgument,
                    "The Proposal id is not a Motif id. Use an id that `motif proposals` lists.");
            if (!Guid.TryParse(request.TextId, out var textId))
                return Refuse("difference.invalid-text", FailureReason.InvalidArgument,
                    "The Text id is not a GUID. Use an id that `motif texts list` shows.");

            // An explicit historical comparison can use completed evidence after a stopped retry.
            var trial = Trials.ListFor(database, project, request.ProposalId)
                .FirstOrDefault(record => request.JobId is null
                    ? record.Status == JobStatus.Completed : record.JobId == request.JobId);
            if (trial is null)
                return Refuse("difference.no-trial", FailureReason.NotFound, request.JobId is null
                    ? "The Proposal has no completed Trial. Run: motif proposal trial --project <fwdata> <proposalId>"
                    : "The Proposal has no Trial with that job id.");
            if (TrialSampleKind.IsWorkingSet(trial.Sample))
                return Refuse(RefusalCodes.TrialWorkingSetNotAGate, FailureReason.Refused,
                    "That Trial measured only a chosen word list (a working-set Trial), so a Difference cannot be produced from it. " +
                    "Run a Trial (`motif trial <id>`).");
            if (trial.Status != JobStatus.Completed)
                return Refuse("difference.trial-incomplete", FailureReason.Refused,
                    "The Trial did not complete. Trial the Proposal again before comparing it.");
            if (trial.Freshness == TrialFreshness.ContentUnreadable)
                return CommandOutcome<ProposalDifferenceResponse>.Refused(
                    Trials.ContentUnreadableRefusal(project.FullFwDataPath, request.ProposalId));

            var saved = new ProposalDifferenceRepository(database);
            var existing = saved.FindFor(request.ProposalId, textId.ToString("D"), reference);
            var sourceValidated = reference == ProposalDifferenceReferences.SourceValidated
                ? SourceValidatedDecisions.Read(database) : null;
            var decided = saved.ProposalIsDecided(request.ProposalId);
            if (existing is not null && IsSameComparison(existing.Summary, trial, reference, sourceValidated?.Digest) &&
                (existing.WordDetailKept || decided) &&
                (decided || saved.WordRowsReadable(existing.Summary.DifferenceId)))
                return ReadBack(database, existing.Summary.DifferenceId);
            if (decided) return Decided();
            if (cursorDifference is not null) return Stale();

            var assessments = new AssessmentRepository(database);
            var job = new JobRepository(database).Get(trial.JobId) ?? throw new InvalidDataException("Trial job not found.");
            var input = TrialJobInput.Parse(job.InputJson);
            if (!trial.AssessmentIds.TryGetValue(AssessmentKinds.Coverage, out var afterId))
                return Refuse("difference.no-parse-assessment", FailureReason.Refused,
                    "The Trial recorded no Coverage Assessment, so there are no parses to compare.");
            // A Trial over several writing systems is compared one writing system at a time, then joined.
            var writingSystems = trial.WritingSystems?.Where(side => side.AssessmentIds.ContainsKey(AssessmentKinds.Coverage))
                .Select(side => (Id: side.WritingSystemId, AfterId: side.AssessmentIds[AssessmentKinds.Coverage]))
                .ToArray() ?? [(Id: (string?)null, AfterId: afterId)];
            var sides = new List<(AssessmentRecord? Before, AssessmentRecord After)>();
            foreach (var side in writingSystems)
            {
                var measured = assessments.GetSelected(side.AfterId);
                var recorded = WritingSystemEvidence.BeforeRunIds(input, side.Id).Select(assessments.GetSelected).ToArray();
                var earlier = BeforeEvidenceMerge.Merge(recorded.Where(record =>
                    record.Kind == AssessmentKinds.Coverage && record.Assessor == measured.Assessor &&
                    BeforeAssessmentReuse.MatchesBaseline(database, record, measured)).ToArray(), measured);
                var noBefore = NoBeforeMessage(recorded, earlier, measured);
                if (noBefore is not null)
                    return Refuse("difference.no-before", FailureReason.Refused, noBefore);
                sides.Add((earlier, measured));
            }
            var (before, after) = WritingSystemEvidence.Worst(sides);

            var key = ProjectWorkspaceKey.Compute(project);
            var baselines = new BaselineRepository(database);
            var evidence = baselines.GetCurrentEvidence(key);
            if (evidence is null)
                return Refuse("difference.no-baseline", FailureReason.NotFound,
                    SIL.Motif.Commands.Queries.BaselineAdvice.Missing("The project has no Baseline.", project.FullFwDataPath));
            if (!evidence.Baseline.Token.HasSameSemanticIdentity(trial.Baseline))
                return Refuse("difference.baseline-changed", FailureReason.Refused,
                    "The project changed after this Trial ran, so its recorded decisions may differ. Trial the Proposal again.");
            var summaryText = evidence.Summary.EveryText().FirstOrDefault(text => text.TextId == textId);
            if (summaryText is null)
                return Refuse("difference.text-not-found", FailureReason.NotFound,
                    "The current Baseline has no Text with that id. Use an id that `motif texts list` shows.");
            var read = baselines.ReadCurrentSelectionIndexes(key, [textId])
                ?? throw new InvalidDataException("The Baseline vanished during the read.");
            if (!read.Baseline.Token.HasSameSemanticIdentity(trial.Baseline))
                return Refuse("difference.baseline-changed", FailureReason.Refused,
                    "The project changed after this Trial ran, so its recorded decisions may differ. Trial the Proposal again.");
            var text = read.Texts.Single();

            Built built;
            try { built = Build(text, before!.Words!, after.Words!, sourceValidated, progress, cancellationToken); }
            catch (DifferenceRefusalException refusal) { return CommandOutcome<ProposalDifferenceResponse>.Refused(refusal.Refusal); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Cancelled(); }
            var summary = ProposalDifferenceSummaries.Create(built, trial.JobId, request.ProposalId, before, after, text,
                JsonSerializer.Serialize(read.Baseline.Token, Json), reference, sourceValidated?.Digest, sourceValidated?.Unreadable);
            if (cancellationToken.IsCancellationRequested) return Cancelled();
            // Publish checks the token once more just before it commits, and rolls back when it was cancelled.
            try { saved.Publish(new NewProposalDifference(summary, built.Words), cancellationToken); }
            catch (ProposalDecidedException) { return Decided(); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Cancelled(); }
            return ReadBack(database, summary.DifferenceId);
        });
    }

    private static bool IsReference(string? reference) =>
        reference is ProposalDifferenceReferences.Human or ProposalDifferenceReferences.SourceValidated;

    private static CommandOutcome<ProposalDifferenceResponse> Cancelled() =>
        Refuse(RefusalCodes.DifferenceCancelled, FailureReason.Cancelled,
            "The comparison was cancelled before anything was saved.");

    private static CommandOutcome<ProposalDifferenceResponse> Decided() =>
        Refuse("difference.proposal-decided", FailureReason.Refused,
            "The Proposal is decided, so its word detail is gone and a new comparison would not be kept. " +
            "Read the saved summary with: motif proposal trial --project <fwdata> <id>");

    // Same Trial, Baseline, policy, reference and staged decisions: the saved result already answers it.
    private static bool IsSameComparison(ProposalDifferenceSummary summary, TrialRecord trial, string reference,
        string? decisionsDigest) =>
        summary.TrialJobId == trial.JobId && summary.Policy == new ProposalDifferencePolicy() &&
        summary.Reference == reference && summary.DecisionsDigest == decisionsDigest &&
        JsonSerializer.Deserialize<BaselineToken>(summary.BaselineToken, Json) is { } token &&
        token.HasSameSemanticIdentity(trial.Baseline);

    // Says which condition left the Trial without a usable before side, and what to do about it.
    private static string? NoBeforeMessage(IReadOnlyList<AssessmentRecord> recorded, AssessmentRecord? before,
        AssessmentRecord after)
    {
        if (recorded.Count == 0)
            return "No Baseline Assessment was recorded for this Trial, so there is no before side. " +
                "Re-run the Trial with: motif proposal trial --project <fwdata> <proposalId>; it now records one.";
        if (!recorded.Any(record => record.Kind == AssessmentKinds.Coverage && record.Assessor == after.Assessor))
            return $"The Trial's Baseline Assessments include no Coverage Assessment by the assessor '{after.Assessor}' " +
                "that measured the Trial. Re-run the Trial so its Baseline is assessed with the same assessor.";
        if (before is null)
            return "The Baseline changed since the Trial: its Baseline Coverage Assessment was taken on a different " +
                "Baseline token. Recapture the Baseline, then re-run the Trial.";
        if (before.Words is not { Count: > 0 } || after.Words is not { Count: > 0 })
            return "A Coverage Assessment of this Trial has no per-word results to compare. " +
                "Re-run the Trial so both sides record their words.";
        return null;
    }

    /// <summary>Reads a saved Difference's summary and one page of its matching words.</summary>
    public static CommandOutcome<ProposalDifferenceResponse> Show(ProposalDifferenceShowRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CursorOffset() < 0 || request.Limit is < 1 or > 200)
            return Refuse(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned and the limit between 1 and 200.");
        ProposalDifferenceBucket? bucket = null;
        if (request.Bucket is not null)
        {
            if (!TryParseBucket(request.Bucket, out var parsed))
                return Refuse("difference.invalid-bucket", FailureReason.InvalidArgument,
                    "Choose a category code such as delta.regression, delta.overgeneration or delta.improved.unique.");
            bucket = parsed;
        }
        HumanAgreementLimitation? limitation = null;
        if (request.Limitation is not null)
        {
            if (!TryParseLimitation(request.Limitation, out var parsedLimitation))
                return Refuse("difference.invalid-limitation", FailureReason.InvalidArgument,
                    "Choose a limitation code such as capped, timed-out, projection-unavailable or parser-refused.");
            limitation = parsedLimitation;
        }
        string? word = null;
        if (request.Word is not null)
        {
            var trimmed = request.Word.Trim();
            if (trimmed.Length == 0)
                return Refuse("difference.invalid-word", FailureReason.InvalidArgument,
                    "Give the word to show places for, or leave the word out.");
            word = Nfd(trimmed);
        }
        string? textFilter = null;
        if (request.TextId is not null)
        {
            if (!Guid.TryParse(request.TextId, out var narrowedText))
                return Refuse("difference.invalid-text", FailureReason.InvalidArgument,
                    "The Text id is not a GUID. Use an id that `motif texts list` shows.");
            textFilter = narrowedText.ToString("D");
        }
        if (request.Reference is not null && !IsReference(request.Reference))
            return Refuse("difference.invalid-reference", FailureReason.InvalidArgument,
                "The reference is human or source-validated.");
        if ((request.TextId is not null || request.Reference is not null) && request.ProposalId is null)
            return Refuse(RefusalCodes.DifferenceTextNeedsProposal, FailureReason.InvalidArgument,
                "Text and reference choose among one Proposal's saved Differences, so give the Proposal as well.");
        foreach (var state in new[] { request.BeforeState, request.AfterState })
            if (state is not null && !IsStateName(state))
                return Refuse("difference.invalid-state", FailureReason.InvalidArgument,
                    "Choose a state such as approved-unique, approved-with-alternatives, no-approved-match or no-parse.");

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            Refuse("difference.none", FailureReason.NotFound, "No saved Difference was found. Run: motif difference produce --project <fwdata> --proposal <id> --text <guid>"),
            (database, _) =>
        {
            var repository = new ProposalDifferenceRepository(database);
            var id = request.DifferenceId ?? (request.ProposalId is null ? null
                : repository.LatestFor(request.ProposalId, textFilter, request.Reference));
            if (id is null && request.ProposalId is not null && (textFilter ?? request.Reference) is not null &&
                repository.ListFor(request.ProposalId).Total > 0)
                return Refuse("difference.none", FailureReason.NotFound,
                    "The Proposal has no saved Difference for that Text and reference. Leave them out to read the newest, " +
                    "or read one of its other saved Differences by Text, reference or id.");
            if (id is null && request.ProposalId is not null && repository.ProposalIsDecided(request.ProposalId))
                return Refuse("difference.none", FailureReason.NotFound,
                    "This Proposal was decided and has no saved Difference, and a new one cannot be made for a decided Proposal.");
            if (id is null)
                return Refuse("difference.none", FailureReason.NotFound,
                    "No saved Difference was found. Run: motif difference produce --project <fwdata> --proposal <id> --text <guid>");
            if (request.DifferenceId is null && request.ProposalId is not null && !SummaryReadable(repository, id))
                return Unreadable(request.ProposalId, repository.ListFor(request.ProposalId).Damaged
                    .Where(item => (textFilter is null || item.TextId == textFilter) &&
                        (request.Reference is null || item.Reference == request.Reference)).ToArray());
            return Show(database, id, new ProposalDifferenceFilter(request.CouldBeBad, bucket,
                request.BeforeState, request.AfterState, limitation, word), word is null ? request.CursorOffset() : 0, word is null ? request.Limit : 1,
                word is null ? null : new ProposalDifferenceOccurrenceRequest(word, request.CursorOffset(), request.Limit),
                cancellationToken);
        });
    }

    private static bool SummaryReadable(ProposalDifferenceRepository repository, string differenceId)
    {
        try { return repository.GetSummary(differenceId) is not null; }
        catch (InvalidDataException) { return false; }
    }

    // Names every Difference that cannot be read, so a person can tell which one to make again.
    private static CommandOutcome<ProposalDifferenceResponse> Unreadable(string proposalId,
        IReadOnlyList<ProposalDifferenceDamaged> damaged)
    {
        var named = string.Join("; ", damaged.Take(5).Select(item =>
            $"Text {item.TextId}, {item.Reference} decisions, made {item.CreatedUtc}, id {item.DifferenceId}"));
        var more = damaged.Count > 5 ? $" and {damaged.Count - 5} more" : "";
        return CommandOutcome<ProposalDifferenceResponse>.Refused(new Refusal(RefusalCodes.DifferenceUnreadable,
            FailureReason.StoreInconsistent,
            $"None of the Proposal's saved Differences can be read: {named}{more}. Make the Difference again to " +
            "replace it: motif difference produce --project <fwdata> --proposal <id> --text <guid>",
            ProposalDifferenceDamagedFacts.ToFacts(proposalId, damaged)));
    }

    private static CommandOutcome<ProposalDifferenceResponse> Show(MotifDatabase database,
        string differenceId, ProposalDifferenceFilter filter, int offset, int limit,
        ProposalDifferenceOccurrenceRequest? occurrences = null, CancellationToken cancellationToken = default)
    {
        var page = new ProposalDifferenceRepository(database).ReadPage(differenceId, filter, offset, limit, occurrences,
            cancellationToken);
        if (page is null)
            return Refuse("difference.none", FailureReason.NotFound, "There is no Difference with that id.");
        var next = ResultPaging.NextCursor(offset, page.Words.Count, page.Matching);
        var words = page.Words;
        IReadOnlyList<ProposalDifferenceUnreadableEvidence>? unreadable = null;
        if (page.Saved.Summary.Reference == ProposalDifferenceReferences.SourceValidated && words.Count > 0)
        {
            var decisions = SourceValidatedDecisions.Read(database);
            words = decisions.WithEvidence(words);
            if (decisions.Unreadable.Count > 0) unreadable = decisions.Unreadable;
        }
        var list = new ProposalDifferenceRepository(database).ListFor(page.Saved.Summary.ProposalId);
        return CommandOutcome<ProposalDifferenceResponse>.Success(new ProposalDifferenceResponse(
            page.Saved.Summary, words, page.Matching, next, page.Saved.WordDetailKept, page.Occurrences, unreadable,
            list.Items, list.Total, list.Unreadable, list.Damaged, page.WordsUnreadable ? null : page.Stored,
            page.WordsUnreadable));
    }

    private static CommandOutcome<ProposalDifferenceResponse> Refuse(string code, FailureReason reason, string message) =>
        CommandOutcome<ProposalDifferenceResponse>.Refused(new Refusal(code, reason, message));

    private static bool TryParseBucket(string code, out ProposalDifferenceBucket bucket)
    {
        try
        {
            var options = new JsonSerializerOptions();
            options.Converters.Add(new StrictStringEnumConverter<ProposalDifferenceBucket>());
            bucket = JsonSerializer.Deserialize<ProposalDifferenceBucket>(JsonSerializer.Serialize(code), options);
            return true;
        }
        catch (JsonException) { bucket = default; return false; }
    }

    private static bool TryParseLimitation(string code, out HumanAgreementLimitation limitation)
    {
        try
        {
            var options = new JsonSerializerOptions();
            options.Converters.Add(new StrictStringEnumConverter<HumanAgreementLimitation>());
            limitation = JsonSerializer.Deserialize<HumanAgreementLimitation>(JsonSerializer.Serialize(code), options);
            return true;
        }
        catch (JsonException) { limitation = default; return false; }
    }

    private static bool IsStateName(string name) => name == NoStateName ||
        Enum.GetValues<HumanAgreementApprovalState>().Any(state => ProposalDifferenceRepository.ApprovalStateName(state) == name);

    /// <summary>A built comparison: the words to store with their places, and the tally that counts every word.</summary>
    internal sealed record Built(IReadOnlyList<NewProposalDifferenceWord> Words, ProposalDifferenceTally Tally,
        int UnboundOccurrences, int MeasuredWordsOutsideText);

    // One spelling's places counted without keeping them; a spelling several wordforms claim is unbound.
    private sealed class FormCount
    {
        public Guid Wordform;
        public int Places;
        public bool Conflict;
    }

    // Joins on the key AssessmentComparer.JoinKey gives a word, so a Trial and a comparison agree on one spelling.
    private static Dictionary<string, AssessedWord> OnePerForm(IReadOnlyList<AssessedWord> words, string side)
    {
        var byForm = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        foreach (var group in words.GroupBy(word => word.Word.Normalize(NormalizationForm.FormD)))
        {
            var distinct = group.Select(word => JsonSerializer.Serialize(word.Morphology is not { } found ? null
                    : found with { Analyses = [.. found.Analyses.Select(analysis => analysis with { Occurrences = null })] }, Json))
                .Distinct(StringComparer.Ordinal).Count();
            if (distinct > 1)
                throw new DifferenceRefusalException(new Refusal("difference.duplicate-parse-rows", FailureReason.StoreInconsistent,
                    $"The {side} Assessment holds several different parses for '{group.Key}', so no one of them can be compared."));
            byForm[group.Key] = group.First();
        }
        return byForm;
    }

    internal sealed class DifferenceRefusalException(Refusal refusal) : Exception(refusal.Message)
    {
        public Refusal Refusal { get; } = refusal;
    }

    private static Built Build(SIL.Motif.Host.Texts.BaselineTextReadIndex text, IReadOnlyList<AssessedWord> beforeWords,
        IReadOnlyList<AssessedWord> afterWords, SourceValidatedDecisions? sourceValidated,
        IProgress<AssessmentProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report(new AssessmentProgress(AssessmentStage.SelectingWords, 0, null, "Reading the Text."));
        var before = OnePerForm(beforeWords, "before");
        var after = OnePerForm(afterWords, "after");
        var wordforms = text.Wordforms.ToDictionary(wordform => wordform.WordformId);
        var byForm = new Dictionary<string, FormCount>(StringComparer.Ordinal);
        var unbound = 0;
        var inText = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var token in line.Tokens)
            {
                foreach (var form in token.Forms) inText.Add(Nfd(form.Text));
                if (token.Status is null || token.WordformId is not { } wordformId) continue;
                var measured = MeasuredForms(token, before, after);
                if (measured.Length != 1) { unbound++; continue; }
                if (!byForm.TryGetValue(measured[0], out var count))
                    byForm[measured[0]] = count = new FormCount { Wordform = wordformId };
                count.Places++;
                if (count.Wordform != wordformId) count.Conflict = true;
            }
        }

        var tally = new ProposalDifferenceTally();
        var done = 0;
        // About a hundred reports however many words: each one is posted to the window.
        var every = Math.Max(1, byForm.Count / 100);
        foreach (var (form, count) in byForm.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (done++ % every == 0)
                progress?.Report(new AssessmentProgress(AssessmentStage.Finalizing, done - 1, byForm.Count,
                    "Comparing words."));
            if (count.Conflict) { unbound += count.Places; continue; }
            var wordform = wordforms[count.Wordform];
            var decisions = wordform.Analyses.Select(analysis => new HumanAnalysisDecision(
                CanonicalId.FromGuid(analysis.AnalysisId).Value,
                GradeOf(sourceValidated is null ? analysis.Opinion : sourceValidated.OpinionFor(analysis.AnalysisId)),
                analysis.Identity)).ToArray();
            var incorrect = sourceValidated is null ? wordform.IncorrectSpelling
                : sourceValidated.IncorrectWordforms.Contains(wordform.WordformId);
            var compiled = HumanAgreementClassifier.Compile(decisions,
                incorrect ? CapturedSpellingStatus.Incorrect : CapturedSpellingStatus.Undecided);
            var facts = HumanAgreementDifferenceClassifier.Compare(before.GetValueOrDefault(form)?.Morphology,
                after.GetValueOrDefault(form)?.Morphology, compiled);
            if (sourceValidated is not null)
                facts = sourceValidated.MarkDisagreements(facts, wordform.Analyses.Select(analysis => analysis.AnalysisId)) with
                {
                    WordformId = CanonicalId.FromGuid(wordform.WordformId).Value,
                };
            tally.Add(form, facts, count.Places);
        }

        // A second look at the Text finds the first places of only the words that are listed.
        var listed = tally.Listed();
        var places = listed.ToDictionary(word => word.Form, _ => new List<ProposalDifferenceOccurrence>(), StringComparer.Ordinal);
        if (places.Count > 0)
            foreach (var line in text.Lines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var token in line.Tokens)
                {
                    if (token.Status is null || token.WordformId is null) continue;
                    var measured = MeasuredForms(token, before, after);
                    if (measured.Length != 1 || !places.TryGetValue(measured[0], out var list)) continue;
                    if (list.Count < ProposalDifferenceListing.MostPlacesPerWord)
                        list.Add(new ProposalDifferenceOccurrence(text.TextId.ToString("D"), line.SegmentId.ToString("D"),
                            token.OccurrenceIndex, line.Number));
                }
            }
        var words = listed.Select(word => new NewProposalDifferenceWord(word.Form, word.Facts, places[word.Form],
            word.Occurrences)).ToArray();
        var outside = before.Keys.Concat(after.Keys).Distinct(StringComparer.Ordinal).Count(form => !inText.Contains(form));
        return new Built(words, tally, unbound, outside);
    }

    // The measured spellings a token stands for; one that names two is counted for neither.
    private static string[] MeasuredForms(SIL.Motif.Host.Texts.BaselineTextReadToken token,
        Dictionary<string, AssessedWord> before, Dictionary<string, AssessedWord> after) =>
        token.Forms.Select(form => Nfd(form.Text)).Where(form => form.Length > 0).Distinct(StringComparer.Ordinal)
            .Where(form => before.ContainsKey(form) || after.ContainsKey(form)).ToArray();

    internal static string GradeOf(string opinion) => opinion switch
    {
        "approved" => ReadingGrade.Approved,
        "disapproved" => ReadingGrade.Disapproved,
        "unknown" => ReadingGrade.Candidate,
        _ => throw new DifferenceRefusalException(new Refusal("difference.unexpected-opinion", FailureReason.StoreInconsistent,
            $"The captured decisions hold an opinion '{opinion}' that is not approved, disapproved or unknown. Capture the Baseline again.")),
    };

    private static string Nfd(string value) => value.Trim().Normalize(NormalizationForm.FormD);
}
