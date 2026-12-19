using System.Text.Json;
using System.Globalization;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Projection.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using ContractProposal = SIL.Motif.Contract.Model.Proposal;

namespace SIL.Motif.Commands.Catalog;

/// <summary>Lists every Proposal with the numbers its latest Trial measured beside today's.</summary>
public static class ProposalStandingsCommand
{
    private static readonly JsonSerializerOptions DraftJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Groups the project's Proposals by what the person should do with each.</summary>
    public static CommandOutcome<ProposalStandings> Read(ProposalStandingsRequest request) => Read(request, parserPath: null);

    /// <summary>Groups the project's Proposals using the caller's selected parser for Trial freshness.</summary>
    public static CommandOutcome<ProposalStandings> Read(ProposalStandingsRequest request, string? parserPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Status is not null && !Statuses.Contains(request.Status, StringComparer.Ordinal))
            return CommandOutcome<ProposalStandings>.Refused(new Refusal("proposal.unknown-status",
                FailureReason.InvalidArgument,
                $"'{request.Status}' is not a Proposal status. Use one of: {string.Join(", ", Statuses)}.",
                new Dictionary<string, string> { ["status"] = request.Status }));
        var attributed = request.Applied || request.Composer is not null;
        if (request.Composer is not null && string.IsNullOrWhiteSpace(request.Composer))
            return CommandOutcome<ProposalStandings>.Refused(new Refusal(RefusalCodes.ProposalComposerBlank,
                FailureReason.InvalidArgument,
                "--composer names the verb that made the changes, such as compose-author-phoneme or import, " +
                "or unknown for changes no verb recorded. Run `motif proposals --applied --json` to see the verbs applied Proposals name."));
        if (request.Composer is not null && !ComposerVerbNames.Known.Contains(request.Composer, StringComparer.Ordinal))
            return CommandOutcome<ProposalStandings>.Refused(new Refusal(RefusalCodes.ProposalUnknownComposer,
                FailureReason.InvalidArgument,
                $"'{request.Composer}' is not a composer verb. Use one of: {string.Join(", ", ComposerVerbNames.Known)}.",
                new Dictionary<string, string> { ["composer"] = request.Composer }));
        if (attributed && request.Status is not null && request.Status != ManifestStatus.Applied)
            return CommandOutcome<ProposalStandings>.Refused(new Refusal(RefusalCodes.ProposalAppliedStatusConflict,
                FailureReason.InvalidArgument,
                $"--applied and --composer list applied Proposals, so --status '{request.Status}' cannot go with them. " +
                "Drop --status, or use --status applied.",
                new Dictionary<string, string> { ["status"] = request.Status }));
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, CommandOutcome<ProposalStandings>.Success(new([], 0)),
            (database, project) => Read(database, project, request.IncludeSetAside, parserPath,
                attributed ? ManifestStatus.Applied : request.Status, attributed, request.Composer, request.Label?.Trim()));
    }

    /// <summary>The statuses a <see cref="ProposalStandingsRequest.Status"/> filter accepts.</summary>
    public static readonly IReadOnlyList<string> Statuses =
    [
        "draft", ManifestStatus.Proposed, ManifestStatus.Deferred, ManifestStatus.Applied, ManifestStatus.Rejected,
        ManifestStatus.Superseded, ManifestStatus.Withdrawn,
    ];

    /// <summary>Reads the standings from an open store.</summary>
    public static CommandOutcome<ProposalStandings> Read(MotifDatabase database, ProjectLocator project,
        bool includeSetAside, string? parserPath = null, string? status = null, bool attributed = false,
        string? composer = null, string? onlyLabel = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        OperationRegistryBootstrap.Initialize();
        var repository = new ProposalRepository(database);
        var shared = new SharedAssessmentReads(database);
        var allProposals = repository.List(new ProposalListFilter(IncludeArchived: true));
        var listed = allProposals.Where(IsListed).ToArray();
        // A set-aside Proposal nobody asked to see is on no card and in no overlap: skip its Trial.
        var needTrial = listed.Where(record => IsShown(record, includeSetAside, status) || !IsSetAside(record))
            .Select(record => record.ProposalId.Value).ToHashSet(StringComparer.Ordinal);
        var latestTrials = Trials.LatestForAll(database, project, parserPath, needTrial.Contains, shared,
            includeDryRun: false, preloadedProposals: allProposals);
        shared.ClearWork();
        var candidates = new List<Candidate>();
        var unreadable = new List<UnreadableProposal>();
        foreach (var record in listed)
        {
            try
            {
                candidates.Add(Load(record, latestTrials));
            }
            catch (Exception exception) when (Trials.IsUnreadableStoredProposal(exception))
            {
                unreadable.Add(new UnreadableProposal(record.ProposalId.Value,
                    record.Label ?? record.ProposalId.Value, ReasonOf(exception), record.DraftName));
            }
        }
        // Today's Overview reads the Baseline, so a project with no Trial must not pay for it on every open.
        Lazy<CommandOutcome<CurrentEvidenceSnapshot>>? currentEvidence = new(() =>
            OverviewCommand.ReadCurrentForOverview(database, project, forOverview: true));
        Func<CommandOutcome<CurrentEvidenceSnapshot>> readCurrent = () => currentEvidence.Value;
        var today = new Lazy<OverviewResponse?>(() =>
            OverviewCommand.OverviewCurrent(database, project, readCurrent, includeWordContext: false) is { Succeeded: true } read ? read.Value : null);

        var changedWords = candidates.ToDictionary(candidate => candidate.Record.ProposalId.Value,
            candidate => ChangedWordsOf(candidate), StringComparer.Ordinal);
        var commentCounts = new ProposalDiscussionRepository(database).CommentCounts();
        var firstFinalized = ReadFirstFinalized(database);
        var readProposals = ReadSeenProposals(database);
        var requestLinks = new RequestRepository(database).LinkedProposals();
        var appliedComposers = attributed ? ProposalAppliedRecord.ReadComposers(database) : null;
        var meta = BacklogCommands.ProposalMetaReader(database);
        var cards = new List<ProposalCard>();
        var lostTargets = new List<(int Index, TrialRecord Trial)>();
        foreach (var candidate in candidates)
        {
            var group = GroupOf(candidate);
            if (status is null ? group == ProposalGroup.SetAside && !includeSetAside : !HasStatus(candidate, status)) continue;
            var id = candidate.Record.ProposalId.Value;
            IReadOnlyList<AppliedComposerView>? made = null;
            if (appliedComposers is not null)
            {
                // A Receipt from before composers were kept names none, so its changes are unknown.
                var recorded = appliedComposers.GetValueOrDefault(id) ?? [];
                if (recorded.Count == 0) recorded = [new AppliedComposerView(OperationComposers.Unknown, [], [])];
                made = composer is null ? recorded
                    : [.. recorded.Where(item => string.Equals(item.Composer, composer, StringComparison.Ordinal))];
                if (made.Count == 0) continue;
            }
            var tagged = meta(id);
            if (onlyLabel is not null && !tagged.Labels.Contains(onlyLabel, StringComparer.Ordinal)) continue;
            var mine = changedWords[id];
            var alsoChangedBy = mine.Count == 0 ? [] : candidates
                .Where(other => other.Record.ProposalId.Value != id &&
                    GroupOf(other) != ProposalGroup.SetAside &&
                    changedWords[other.Record.ProposalId.Value].Overlaps(mine))
                .Select(other => other.Record.ProposalId.Value).ToArray();
            var label = candidate.Record.Label ?? (candidate.IsPendingDraft ? "Your changes" : id);
            var (summary, hasComparableAfter) = candidate.Trial is null
                ? (null, false)
                : Summarize(database, project, candidate, today.Value, readCurrent);
            if (hasComparableAfter && candidate.Trial!.AssessmentIds.ContainsKey(AssessmentKinds.Correctness))
                lostTargets.Add((cards.Count, candidate.Trial));
            cards.Add(new ProposalCard(id, label, candidate.Record.Status, group, candidate.IsPendingDraft,
                ChangeKinds(candidate.Proposal), candidate.Standing, summary, alsoChangedBy)
                {
                    IsDraft = candidate.Record.DraftName is not null,
                    HasRationale = candidate.Record.Rationale is not null,
                    RationaleNew = candidate.Record.Rationale is not null && !ProposalCommands.RationaleLookedAt(
                        database, ProposalRecordMapping.ToManifest(candidate.Record)),
                    HasNote = commentCounts.ContainsKey(id),
                    IsUnread = IsUnread(candidate, readProposals),
                    Builder = Metadata(candidate.Proposal, "builtBy"),
                    Model = Metadata(candidate.Proposal, "model"),
                    Question = Metadata(candidate.Proposal, "question"),
                    FirstFinalizedUtc = firstFinalized.GetValueOrDefault(id),
                    RequestId = requestLinks.GetValueOrDefault(id),
                    AppliedComposers = made,
                    Labels = tagged.Labels.Count == 0 ? null : tagged.Labels,
                    Links = tagged.Links.Count == 0 ? null : tagged.Links,
                });
        }
        // Release the Coverage snapshot before reading Correctness so both full-universe tables never coexist.
        currentEvidence = null;
        today = null;
        if (lostTargets.Count > 0)
        {
            var assessments = new AssessmentRepository(database);
            var beforeId = EvidenceSets.CurrentIds(database, project).Value?.MeasurementIds
                .GetValueOrDefault(AssessmentKinds.Correctness);
            AssessmentRecord? loadedBefore = null;
            var beforeLoaded = false;
            foreach (var (index, trial) in lostTargets)
            {
                if (!trial.AssessmentIds.TryGetValue(AssessmentKinds.Correctness, out var trialId)) continue;
                AssessmentRecord trialCorrectness;
                try
                {
                    trialCorrectness = assessments.GetForCorrectness(trialId);
                    if (!beforeLoaded)
                    {
                        beforeLoaded = true;
                        if (beforeId is not null)
                        {
                            IReadOnlySet<string>? scopeWords = lostTargets.Count == 1
                                ? ExpandNormalizedWords(trialCorrectness)
                                : null;
                            loadedBefore = assessments.GetForCorrectness(beforeId, scopeWords);
                        }
                    }
                }
                catch (KeyNotFoundException)
                {
                    continue;
                }
                var lost = LostApproved(trial, loadedBefore, trialCorrectness);
                cards[index] = cards[index] with
                {
                    Trial = cards[index].Trial! with
                    {
                        LostApproved = lost.Count,
                        LostApprovedKnown = lost.Known,
                        LostApprovedWords = lost.Words,
                    },
                };
            }
        }

        var setAside = candidates.Count(candidate => GroupOf(candidate) == ProposalGroup.SetAside);
        return CommandOutcome<ProposalStandings>.Success(new ProposalStandings(
            cards.OrderBy(card => card.Group).ThenBy(card => card.Label, StringComparer.CurrentCultureIgnoreCase)
                .ToArray(), setAside) { Unreadable = unreadable });
    }

    /// <summary>Whether the Proposal's group is set aside, which its record alone decides.</summary>
    private static bool IsSetAside(ProposalRecord record) => record.DraftName is null &&
        record.Status is not (ManifestStatus.Proposed or ManifestStatus.Deferred);

    private static bool IsShown(ProposalRecord record, bool includeSetAside, string? status) =>
        status is null ? includeSetAside || !IsSetAside(record)
            : status == "draft" ? record.DraftName is not null
            : record.DraftName is null && record.Status == status;

    private static bool HasStatus(Candidate candidate, string status) => status == "draft"
        ? candidate.Record.DraftName is not null
        : candidate.Record.DraftName is null && candidate.Record.Status == status;

    private static string? Metadata(ContractProposal proposal, string name) =>
        proposal.Extensions is { ValueKind: JsonValueKind.Object } extension &&
        extension.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    /// <summary>Closed is never unread; open is unread until its mark names its latest revision.</summary>
    private static bool IsUnread(Candidate candidate, IReadOnlyDictionary<string, string> readMarks)
    {
        var record = candidate.Record;
        if (candidate.IsPendingDraft) return false;
        if (record.DraftName is null && record.Status is ManifestStatus.Applied or ManifestStatus.Rejected
            or ManifestStatus.Superseded or ManifestStatus.Withdrawn) return false;
        return !readMarks.TryGetValue(record.ProposalId.Value, out var digest) ||
            digest != (record.IntentDigest ?? "none");
    }

    private static Dictionary<string, string> ReadSeenProposals(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, ContentDigest FROM ReviewMarks WHERE EntryKey = $key;";
        command.Parameters.AddWithValue("$key", ReviewMarkKeys.ProposalRead);
        using var reader = command.ExecuteReader();
        var marks = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) marks[reader.GetString(0)] = reader.GetString(1);
        return marks;
    }

    private static IReadOnlyDictionary<string, DateTimeOffset?> ReadFirstFinalized(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, MIN(CreatedUtc) FROM ProposalRevisions GROUP BY ProposalId;";
        using var reader = command.ExecuteReader();
        var dates = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        while (reader.Read())
            dates[reader.GetString(0)] = DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var date) ? date : null;
        return dates;
    }

    private static string ReasonOf(Exception exception)
    {
        var line = exception.Message.Split('\n', 2)[0].Trim();
        return line.Length <= 200 ? line : line[..200] + "...";
    }

    private static bool IsListed(ProposalRecord record) =>
        record.ProposalJson is not null;

    private static Candidate Load(ProposalRecord record, IReadOnlyDictionary<string, TrialRecord> latestTrials)
    {
        var draft = record.DraftName is null ? null
            : JsonSerializer.Deserialize<DraftDocument>(record.ProposalJson!, DraftJsonOptions) ??
                throw new InvalidDataException("Stored Draft content is incomplete.");
        var json = draft is null ? record.ProposalJson! : ProposalCommands.BuildProposalJson(draft);
        // A Draft keeps its label in its own document, as `show` reads it; the record's column is empty until Finalize.
        if (draft is not null && !string.IsNullOrWhiteSpace(draft.Label)) record = record with { Label = draft.Label };
        var proposal = ProposalJsonParser.Parse(json);
        return new Candidate(record, proposal, record.IsPendingChanges && record.DraftName is not null,
            latestTrials.GetValueOrDefault(record.ProposalId.Value));
    }

    private static ProposalGroup GroupOf(Candidate candidate)
    {
        if (candidate.IsPendingDraft) return ProposalGroup.NotAppliedYet;
        if (candidate.Record.DraftName is null &&
            candidate.Record.Status is not (ManifestStatus.Proposed or ManifestStatus.Deferred))
            return ProposalGroup.SetAside;
        return candidate.Standing.Kind switch
        {
            TrialStandingKind.Current => ProposalGroup.WaitingForYou,
            TrialStandingKind.NotTried => ProposalGroup.NotTried,
            _ => ProposalGroup.NeedsAnotherTry,
        };
    }

    private static HashSet<string> ChangedWordsOf(Candidate candidate)
    {
        var words = new HashSet<string>(ProposalCommands.ChangedWords(candidate.Proposal), StringComparer.Ordinal);
        if (candidate.Trial is { WordScope: TrialWordScope.ChosenWords } trial) words.UnionWith(trial.Words);
        return words;
    }

    /// <summary>Counts the changes by the kinds <see cref="ChangeVocabulary"/> names, in the right number.</summary>
    internal static IReadOnlyList<ChangeKindCount> ChangeKinds(ContractProposal proposal) =>
        ChangeVocabulary.Count(proposal)
            .Select(tally => new ChangeKindCount(tally.Kind.Key, tally.Count, tally.Text)).ToArray();

    private static (TrialSummary Summary, bool Comparable) Summarize(MotifDatabase database, ProjectLocator project,
        Candidate candidate, OverviewResponse? today, Func<CommandOutcome<CurrentEvidenceSnapshot>> readCurrent)
    {
        var trial = candidate.Trial!;
        OverviewResponse? after = null;
        if (trial.HasComparableNumbers && !TrialSampleKind.IsWorkingSet(trial.Sample))
        {
            var set = EvidenceSets.ForTrial(database, project, trial);
            var read = set.Succeeded
                ? OverviewCommand.Overview(database, project, set.Value!, readCurrent, includeWordContext: false)
                : null;
            after = read is { Succeeded: true } ? read.Value : null;
        }
        var comparable = after is not null;

        Paired<T> Pair<T>(T? before, T? afterValue, bool hasBefore, Func<T?, T?, bool> moved) =>
            comparable
                ? new Paired<T>(before, afterValue, hasBefore, true, moved(before, afterValue), null)
                : new Paired<T>(before, default, hasBefore, false, false, null);

        var warningsToday = today?.Warnings?.Count;
        var warningsAfter = after?.Warnings?.Count;
        var warnings = new Paired<int?>(warningsToday, warningsAfter, warningsToday is not null,
            warningsAfter is not null, warningsAfter is not null && PairedMoves.Count(warningsToday, warningsAfter),
            null);
        var noLongerFits = candidate.IsPendingDraft
            ? PendingChanges.ReadForSelection(database, project).FitSummary
                .Count(fit => fit.Status == ChangeFitStatus.NoLongerFits)
            : 0;
        var wordTimeToday = today?.Timing.TotalWordTimeMs;
        return (new TrialSummary(trial.JobId, trial.CompletedUtc, trial.Freshness, trial.WordScope,
            Pair(today?.WordCoveragePercent, after?.WordCoveragePercent, today?.WordCoveragePercent is not null,
                PairedMoves.Percent),
            Pair<int>(today?.Accuracy.ApprovedWordsKept ?? 0, after?.Accuracy.ApprovedWordsKept ?? 0, today is not null,
                (before, now) => PairedMoves.Count(before, now)),
            Pair<int>(today?.Accuracy.ApprovedWordCount ?? 0, after?.Accuracy.ApprovedWordCount ?? 0, today is not null,
                (before, now) => PairedMoves.Count(before, now)),
            Pair(wordTimeToday, after?.Timing.TotalWordTimeMs, wordTimeToday is not null, PairedMoves.Time),
            warnings, 0, noLongerFits)
        {
            Work = trial.Work,
        }, comparable);
    }

    private static (int Count, bool Known, IReadOnlyList<LostApprovedWord> Words) LostApproved(
        TrialRecord trial, AssessmentRecord? before, AssessmentRecord trialCorrectness)
    {
        try
        {
            var comparison = ReviewNumbersCommand.Summarize(before, trialCorrectness, trial.Words.Count);
            return (comparison.WordsLosingApprovedAnalysis.Count,
                comparison is { Comparability: ReviewComparability.Compared, EvidenceComplete: true },
                [.. comparison.WordsLosingApprovedAnalysis.Take(TrialSummary.MostLostWordsNamed)
                    .Select(word => new LostApprovedWord(word))]);
        }
        catch (Exception exception) when (exception is ReportRefusalException or ComparisonRefusalException or
            KeyNotFoundException)
        {
            return (0, false, []);
        }
    }

    private static HashSet<string> ExpandNormalizedWords(AssessmentRecord assessment)
    {
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        void AddForms(string word)
        {
            expanded.Add(word);
            expanded.Add(word.Normalize(System.Text.NormalizationForm.FormD));
            expanded.Add(word.Normalize(System.Text.NormalizationForm.FormC));
        }
        foreach (var word in assessment.Selection.Words) AddForms(word);
        foreach (var word in assessment.Words ?? []) AddForms(word.Word);
        return expanded;
    }

    private sealed record Candidate(ProposalRecord Record, ContractProposal Proposal, bool IsPendingDraft,
        TrialRecord? Trial)
    {
        public TrialStanding Standing { get; } = TrialStanding.Of(Trial);
    }
}
