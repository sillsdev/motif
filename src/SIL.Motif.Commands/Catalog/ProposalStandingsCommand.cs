using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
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
    public static CommandOutcome<ProposalStandings> Read(ProposalStandingsRequest request, string? parserPath) =>
        Read(request, parserPath, standings =>
            CommandOutcome<ProposalStandings>.Success(standings with { Proposals = standings.Proposals.ToArray() }));

    /// <summary>
    /// <see cref="Read(ProposalStandingsRequest, string?)"/> handed to <paramref name="present"/> while the store is
    /// open, where a row is read in full only when <paramref name="present"/> takes it.
    /// </summary>
    public static CommandOutcome<ProposalStandings> Read(ProposalStandingsRequest request, string? parserPath,
        Func<ProposalStandings, CommandOutcome<ProposalStandings>> present)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(present);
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
        var opened = false;
        var outcome = ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<ProposalStandings>.Success(new([], 0)),
            (database, project) =>
            {
                opened = true;
                var read = Read(database, project, request.IncludeSetAside, parserPath,
                    attributed ? ManifestStatus.Applied : request.Status, attributed, request.Composer,
                    request.Label?.Trim());
                return read.Succeeded ? present(read.Value!) : read;
            });
        return !opened && outcome.Succeeded ? present(outcome.Value!) : outcome;
    }

    /// <summary>The statuses a <see cref="ProposalStandingsRequest.Status"/> filter accepts.</summary>
    public static readonly IReadOnlyList<string> Statuses =
    [
        "draft", ManifestStatus.Proposed, ManifestStatus.Deferred, ManifestStatus.Applied, ManifestStatus.Rejected,
        ManifestStatus.Superseded, ManifestStatus.Withdrawn,
    ];

    /// <summary>
    /// Reads the standings from an open store. A row is read in full when it is first taken from
    /// <see cref="ProposalStandings.Proposals"/>, so the store must still be open then.
    /// </summary>
    public static CommandOutcome<ProposalStandings> Read(MotifDatabase database, ProjectLocator project,
        bool includeSetAside, string? parserPath = null, string? status = null, bool attributed = false,
        string? composer = null, string? onlyLabel = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        OperationRegistryBootstrap.Initialize();
        var repository = new ProposalRepository(database);
        var summaries = new ProposalSummaries(database.FullPath);
        var (entries, unreadable) = LoadEntries(database, repository, summaries);

        var appliedComposers = attributed ? ProposalAppliedRecord.ReadComposers(database) : null;
        var meta = BacklogCommands.ProposalMetaReader(database);
        var matching = new List<(Entry Entry, IReadOnlyList<AppliedComposerView>? Made)>();
        foreach (var entry in entries)
        {
            if (status is null ? entry.IsSetAside && !includeSetAside : !HasStatus(entry.Record, status)) continue;
            var id = entry.Record.ProposalId.Value;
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
            if (onlyLabel is not null && !meta(id).Labels.Contains(onlyLabel, StringComparer.Ordinal)) continue;
            matching.Add((entry, made));
        }

        // A standing orders the rows, so every open match needs one; it is read without any Assessment words, once.
        var known = entries.ToDictionary(entry => entry.Record.ProposalId.Value,
            entry => (entry.IntentDigest, entry.StoredLabel), StringComparer.Ordinal);
        var standings = new Dictionary<string, Trials.TrialRead?>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, Trials.TrialRead?> ReadStandings(IEnumerable<Entry> wanted)
        {
            var ids = wanted.Select(entry => entry.Record.ProposalId.Value).Where(id => !standings.ContainsKey(id))
                .ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) return standings;
            var trials = Trials.LatestStandingsFor(database, project, parserPath, ids.Contains, known, summaries);
            foreach (var id in ids) standings[id] = trials.GetValueOrDefault(id);
            return standings;
        }
        ReadStandings(matching.Select(match => match.Entry).Where(entry => !entry.IsSetAside));
        var ordered = matching
            .OrderBy(match => GroupOf(match.Entry,
                TrialStanding.Of(standings.GetValueOrDefault(match.Entry.Record.ProposalId.Value)?.Record)))
            .ThenBy(match => match.Entry.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var open = entries.Where(entry => !entry.IsSetAside).ToArray();
        var cards = new CardReader(database, project, meta, ReadStandings, mine =>
        {
            ReadStandings(open);
            return open.Where(other => other.ChangedWords.Overlaps(mine) ||
                    ScopeWords(standings[other.Record.ProposalId.Value]?.Record).Any(mine.Contains))
                .Select(other => other.Record.ProposalId.Value);
        });
        return CommandOutcome<ProposalStandings>.Success(new ProposalStandings(
            new DeferredCards(ordered.Length, (offset, count) => cards.Read(ordered.AsSpan(offset, count).ToArray())),
            entries.Count(entry => entry.IsSetAside)) { Unreadable = unreadable });
    }

    // From a summary where the content still has its hash, else from the content, dropped once the entry is made.
    private static (List<Entry> Entries, List<UnreadableProposal> Unreadable) LoadEntries(MotifDatabase database,
        ProposalRepository repository, ISummaries summaries)
    {
        var found = new Dictionary<CanonicalId, (ProposalRecord Record, ProposalSummary Summary)>();
        var ids = new List<CanonicalId>();
        // One snapshot, so each header and the content hashed for it belong together.
        using (var connection = database.OpenConnection())
        using (var snapshot = connection.BeginTransaction(deferred: true))
        {
            foreach (var header in repository.ListContentHeaders(connection, snapshot))
            {
                var id = header.Record.ProposalId;
                ids.Add(id);
                if (header.ContentRowId is { } rowId && summaries.Find<ProposalSummary>(ProposalSummaries.Proposals,
                        id.Value, ProposalSummaries.Hash(connection, header.Table, header.Column, rowId)) is { } summary)
                    found[id] = (header.Record, summary);
            }
        }
        summaries.Keep(ProposalSummaries.Proposals, ids.Select(id => id.Value).ToHashSet(StringComparer.Ordinal));
        return LoadEntries(repository, ids, found, summaries);
    }

    // Writers are not held off: a row with no summary is read as it stands then, and a discarded one is left out.
    internal static (List<Entry> Entries, List<UnreadableProposal> Unreadable) LoadEntries(
        ProposalRepository repository, IEnumerable<CanonicalId> ids,
        IReadOnlyDictionary<CanonicalId, (ProposalRecord Record, ProposalSummary Summary)>? summarized = null,
        ISummaries? summaries = null)
    {
        var entries = new List<Entry>();
        var unreadable = new List<UnreadableProposal>();
        foreach (var id in ids)
        {
            ProposalRecord record;
            ProposalSummary summary;
            if (summarized is not null && summarized.TryGetValue(id, out var kept))
                (record, summary) = kept;
            else
            {
                // A store that cannot give the content fails the read; only content that cannot be parsed is listed.
                try { record = repository.Get(id); }
                catch (KeyNotFoundException) { continue; }
                if (record.ProposalJson is null) continue;
                var source = record.ProposalJsonBytes is { } bytes
                    ? SHA256.HashData(bytes) : ProposalSummaries.Hash(record.ProposalJson);
                summary = Summarize(record);
                summaries?.Put(ProposalSummaries.Proposals, id.Value, source, summary);
            }
            if (summary.UnreadableReason is { } reason)
                unreadable.Add(new UnreadableProposal(id.Value, record.Label ?? id.Value, reason, record.DraftName));
            else
                entries.Add(new Entry(record, summary));
        }
        return (entries, unreadable);
    }

    // Rows built once, when first taken.
    private sealed class DeferredCards(int count, Func<int, int, ProposalCard[]> read) : IDeferredRows<ProposalCard>
    {
        private readonly ProposalCard?[] _cards = new ProposalCard?[count];

        public int Count => _cards.Length;

        public ProposalCard this[int index] => Slice(index, 1)[0];

        public IReadOnlyList<ProposalCard> Slice(int offset, int limit)
        {
            var start = Math.Min(offset, Count);
            var length = Math.Min(limit, Count - start);
            var first = start;
            while (first < start + length && _cards[first] is not null) first++;
            if (first < start + length)
                read(first, start + length - first).CopyTo(_cards, first);
            return _cards.AsSpan(start, length).ToArray()!;
        }

        public IEnumerator<ProposalCard> GetEnumerator() => Slice(0, Count).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // What rows share: today's numbers and the Baseline's correctness are read once, when a row first needs them.
    private sealed class CardReader(MotifDatabase database, ProjectLocator project,
        Func<string, ProposalMetaView> meta,
        Func<IEnumerable<Entry>, IReadOnlyDictionary<string, Trials.TrialRead?>> readStandings,
        Func<HashSet<string>, IEnumerable<string>> changersOf)
    {
        private Lazy<CommandOutcome<CurrentEvidenceSnapshot>>? _currentEvidence;
        private Lazy<OverviewResponse?>? _today;
        private IReadOnlyDictionary<string, int>? _commentCounts;
        private IReadOnlyDictionary<string, DateTimeOffset?>? _firstFinalized;
        private IReadOnlyDictionary<string, string>? _readProposals;
        private IReadOnlyDictionary<string, string>? _requestLinks;
        private AssessmentRecord? _before;
        private bool _beforeLoaded;

        public ProposalCard[] Read((Entry Entry, IReadOnlyList<AppliedComposerView>? Made)[] rows)
        {
            var standings = readStandings(rows.Select(row => row.Entry));
            // Only the rows of the page read their Trials' Assessment words.
            var shared = new SharedAssessmentReads(database);
            var measured = rows.Select(row => standings[row.Entry.Record.ProposalId.Value] is { } read
                ? Trials.WithWork(database, read, shared) : default).ToArray();
            shared.ClearWork();
            // Today's Overview reads the Baseline, so a project with no Trial must not pay for it on every open.
            CommandOutcome<CurrentEvidenceSnapshot> ReadCurrent() => (_currentEvidence ??= new(() =>
                OverviewCommand.ReadCurrentForOverview(database, project, forOverview: true))).Value;
            _today ??= new Lazy<OverviewResponse?>(() =>
                OverviewCommand.OverviewCurrent(database, project, ReadCurrent, includeWordContext: false)
                    is { Succeeded: true } read ? read.Value : null);
            _commentCounts ??= new ProposalDiscussionRepository(database).CommentCounts();
            _firstFinalized ??= ReadFirstFinalized(database);
            _readProposals ??= ReadSeenProposals(database);
            _requestLinks ??= new RequestRepository(database).LinkedProposals();

            var cards = new ProposalCard[rows.Length];
            var lostTargets = new List<(int Index, TrialRecord Trial)>();
            for (var index = 0; index < rows.Length; index++)
            {
                var (entry, made) = rows[index];
                var record = entry.Record;
                var id = record.ProposalId.Value;
                var trial = standings[id]?.Record;
                var tagged = meta(id);
                var mine = new HashSet<string>(entry.ChangedWords, StringComparer.Ordinal);
                mine.UnionWith(ScopeWords(trial));
                var alsoChangedBy = mine.Count == 0 ? [] : changersOf(mine).Where(other => other != id).ToArray();
                // A Trial whose Assessment words cannot be read keeps its standing and shows no numbers.
                var (summary, hasComparableAfter) = measured[index] is not { } full
                    ? (null, false)
                    : Summarize(database, project, full, entry.IsPendingDraft, _today.Value, ReadCurrent);
                if (hasComparableAfter && trial!.AssessmentIds.ContainsKey(AssessmentKinds.Correctness))
                    lostTargets.Add((index, measured[index]!));
                var standing = TrialStanding.Of(trial);
                cards[index] = new ProposalCard(id, entry.Label, record.Status, GroupOf(entry, standing),
                    entry.IsPendingDraft, entry.ChangeKinds, standing, summary, alsoChangedBy)
                    {
                        IsDraft = record.DraftName is not null,
                        HasRationale = record.Rationale is not null,
                        RationaleNew = record.Rationale is not null && !ProposalCommands.RationaleLookedAt(
                            database, ProposalRecordMapping.ToManifest(record)),
                        HasNote = _commentCounts.ContainsKey(id),
                        IsUnread = IsUnread(entry, _readProposals),
                        Builder = entry.Builder,
                        Model = entry.Model,
                        Question = entry.Question,
                        FirstFinalizedUtc = _firstFinalized.GetValueOrDefault(id),
                        RequestId = _requestLinks.GetValueOrDefault(id),
                        AppliedComposers = made,
                        Labels = tagged.Labels.Count == 0 ? null : tagged.Labels,
                        Links = tagged.Links.Count == 0 ? null : tagged.Links,
                    };
            }
            if (lostTargets.Count > 0) AddLostApproved(cards, lostTargets);
            return cards;
        }

        private void AddLostApproved(ProposalCard[] cards, List<(int Index, TrialRecord Trial)> lostTargets)
        {
            // Release the Coverage snapshot before reading Correctness so both full-universe tables never coexist.
            _currentEvidence = null;
            var assessments = new AssessmentRepository(database);
            var beforeId = EvidenceSets.CurrentIds(database, project).Value?.MeasurementIds
                .GetValueOrDefault(AssessmentKinds.Correctness);
            foreach (var (index, trial) in lostTargets)
            {
                if (!trial.AssessmentIds.TryGetValue(AssessmentKinds.Correctness, out var trialId)) continue;
                var retargets = ApplyAuthorization.SavedRetargets(database, project, trial.ProposalId);
                (int Count, bool Known, IReadOnlyList<LostApprovedWord> Words) lost;
                if (trial.WritingSystems is { } writingSystems)
                {
                    lost = LostApproved(() =>
                        ReviewNumbersCommand.SummarizeWritingSystems(database, trial, writingSystems, retargets));
                }
                else
                {
                    AssessmentRecord trialCorrectness;
                    var before = _before;
                    try
                    {
                        trialCorrectness = assessments.GetForCorrectness(trialId);
                        if (!_beforeLoaded && beforeId is not null)
                        {
                            // One row alone needs only its own words of the Baseline; several share the whole of it.
                            var alone = lostTargets.Count == 1 && cards.Length == 1;
                            before = assessments.GetForCorrectness(beforeId,
                                alone ? ExpandNormalizedWords(trialCorrectness) : null);
                            if (!alone) (_before, _beforeLoaded) = (before, true);
                        }
                    }
                    catch (KeyNotFoundException)
                    {
                        continue;
                    }
                    lost = LostApproved(() =>
                        ReviewNumbersCommand.Summarize(before, trialCorrectness, trial.Words.Count, retargets));
                }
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
    }

    // The words a chosen-word Trial parsed, which count as words its Proposal changes.
    private static string[] ScopeWords(TrialRecord? trial) =>
        trial is { WordScope: TrialWordScope.ChosenWords } ? [.. trial.Words] : [];

    private static bool HasStatus(ProposalRecord record, string status) => status == "draft"
        ? record.DraftName is not null
        : record.DraftName is null && record.Status == status;

    private static string? Metadata(JsonElement? extensions, string name) =>
        extensions is { ValueKind: JsonValueKind.Object } extension &&
        extension.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    /// <summary>Closed is never unread; open is unread until its mark names its latest revision.</summary>
    private static bool IsUnread(Entry entry, IReadOnlyDictionary<string, string> readMarks)
    {
        var record = entry.Record;
        if (entry.IsPendingDraft) return false;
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

    private static ProposalSummary Summarize(ProposalRecord record)
    {
        try
        {
            var draft = record.DraftName is null ? null
                : JsonSerializer.Deserialize<DraftDocument>(record.ProposalJson!, DraftJsonOptions) ??
                    throw new InvalidDataException("Stored Draft content is incomplete.");
            var proposal = ProposalJsonParser.Parse(
                draft is null ? record.ProposalJson! : ProposalCommands.BuildProposalJson(draft));
            return new ProposalSummary
            {
                DraftLabel = draft?.Label,
                // A committed revision is stored under the digest of its own content; a Draft has only its content.
                DraftIntentDigest = draft is null ? null : IntentDigest.Compute(proposal),
                ChangeKinds = ChangeKinds(proposal),
                ChangedWords = [.. ProposalCommands.ChangedWords(proposal)],
                Builder = Metadata(proposal.Extensions, "builtBy"),
                Model = Metadata(proposal.Extensions, "model"),
                Question = Metadata(proposal.Extensions, "question"),
            };
        }
        catch (Exception exception) when (Trials.IsUnreadableStoredProposal(exception))
        {
            return new ProposalSummary { UnreadableReason = ReasonOf(exception) };
        }
    }

    private static ProposalGroup GroupOf(Entry entry, TrialStanding? standing)
    {
        if (entry.IsPendingDraft) return ProposalGroup.NotAppliedYet;
        if (entry.IsSetAside) return ProposalGroup.SetAside;
        return standing!.Kind switch
        {
            TrialStandingKind.Current => ProposalGroup.WaitingForYou,
            TrialStandingKind.NotTried => ProposalGroup.NotTried,
            _ => ProposalGroup.NeedsAnotherTry,
        };
    }

    /// <summary>Counts the changes by the kinds <see cref="ChangeVocabulary"/> names, in the right number.</summary>
    internal static IReadOnlyList<ChangeKindCount> ChangeKinds(ContractProposal proposal) =>
        ChangeVocabulary.Count(proposal)
            .Select(tally => new ChangeKindCount(tally.Kind.Key, tally.Count, tally.Text)).ToArray();

    private static (TrialSummary Summary, bool Comparable) Summarize(MotifDatabase database, ProjectLocator project,
        TrialRecord trial, bool isPendingDraft, OverviewResponse? today,
        Func<CommandOutcome<CurrentEvidenceSnapshot>> readCurrent)
    {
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
        var noLongerFits = isPendingDraft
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
        Func<ReviewNumbersResponse> compare)
    {
        try
        {
            var comparison = compare();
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

    // What a row takes from its document alone.
    internal sealed record ProposalSummary
    {
        public string? UnreadableReason { get; init; }
        public string? DraftLabel { get; init; }
        public string? DraftIntentDigest { get; init; }
        public IReadOnlyList<ChangeKindCount> ChangeKinds { get; init; } = [];
        public IReadOnlyList<string> ChangedWords { get; init; } = [];
        public string? Builder { get; init; }
        public string? Model { get; init; }
        public string? Question { get; init; }
    }

    // What a row is filtered, ordered and overlapped by, without its document.
    internal sealed class Entry
    {
        public Entry(ProposalRecord record, ProposalSummary summary)
        {
            var draft = record.DraftName is not null;
            IntentDigest = draft ? summary.DraftIntentDigest : record.IntentDigest;
            StoredLabel = record.Label;
            // A Draft keeps its label in its own document, as `show` reads it; the record's column is empty until Finalize.
            if (draft && !string.IsNullOrWhiteSpace(summary.DraftLabel)) record = record with { Label = summary.DraftLabel };
            Record = record with { ProposalJson = null, ProposalJsonBytes = null };
            ChangeKinds = summary.ChangeKinds;
            ChangedWords = new HashSet<string>(summary.ChangedWords, StringComparer.Ordinal);
            Builder = summary.Builder;
            Model = summary.Model;
            Question = summary.Question;
        }
        public ProposalRecord Record { get; }
        /// <summary>The digest of the content as it stands: what a Trial's pins are compared with.</summary>
        public string? IntentDigest { get; }
        public string? StoredLabel { get; }
        public IReadOnlyList<ChangeKindCount> ChangeKinds { get; }
        public HashSet<string> ChangedWords { get; }
        public string? Builder { get; }
        public string? Model { get; }
        public string? Question { get; }
        public bool IsPendingDraft => Record.IsPendingChanges && Record.DraftName is not null;
        public bool IsSetAside => Record.DraftName is null &&
            Record.Status is not (ManifestStatus.Proposed or ManifestStatus.Deferred);
        public string Label => Record.Label ?? (IsPendingDraft ? "Your changes" : Record.ProposalId.Value);
    }
}
