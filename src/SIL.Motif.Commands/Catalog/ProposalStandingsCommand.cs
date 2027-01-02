using System.Text.Json;
using System.Globalization;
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
        var headers = repository.ListHeaders();
        var setAsideCount = headers.Count(header => header.HasContent && IsSetAside(header));

        var appliedComposers = attributed ? ProposalAppliedRecord.ReadComposers(database) : null;
        var meta = ProposalMetaCommands.ProposalMetaReader(database);
        var matching = new List<MatchItem>();
        var unreadable = new List<UnreadableProposal>();
        var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
        var known = new Dictionary<string, (string? IntentDigest, string? Label)>(StringComparer.Ordinal);
        foreach (var header in headers)
        {
            if (header.DraftName is null && !header.HasContent)
                throw new InvalidDataException("Stored Proposal JSON must be a non-null BLOB (store inconsistency).");
            if (!header.HasContent) continue;
            if (header.DraftName is null) known[header.ProposalId.Value] = (header.IntentDigest, header.Label);
            if (status is null ? IsSetAside(header) && !includeSetAside : !HasStatus(header, status)) continue;
            var id = header.ProposalId.Value;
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
            if (header.DraftName is not null)
            {
                var draft = TryLoadEntry(repository, header.ProposalId, unreadable, unreadableIds);
                if (draft is null) continue;
                known[id] = (draft.IntentDigest, draft.StoredLabel);
                matching.Add(new MatchItem(header, draft, made));
            }
            else
            {
                matching.Add(new MatchItem(header, Entry: null, made));
            }
        }

        if (matching.Count == 0)
            return CommandOutcome<ProposalStandings>.Success(new ProposalStandings([], setAsideCount) { Unreadable = unreadable });

        // A standing orders the rows, so every open match needs one; it is read without any Assessment words, once.
        var standings = new Dictionary<string, Trials.TrialRead?>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, Trials.TrialRead?> ReadStandings(IEnumerable<string> wantedIds)
        {
            var ids = wantedIds.Where(id => !standings.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) return standings;
            var trials = Trials.LatestStandingsFor(database, project, parserPath, ids.Contains, known);
            foreach (var id in ids) standings[id] = trials.GetValueOrDefault(id);
            return standings;
        }
        ReadStandings(matching.Where(match => !IsSetAside(match.Header)).Select(match => match.Header.ProposalId.Value));
        var ordered = matching
            .OrderBy(match => GroupOf(match.Header,
                TrialStanding.Of(standings.GetValueOrDefault(match.Header.ProposalId.Value)?.Record)))
            .ThenBy(match => match.Entry?.Label ?? LabelOf(match.Header), StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var openHeaders = headers.Where(header => header.HasContent && !IsSetAside(header)).ToArray();
        var changedWords = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        foreach (var match in matching)
            if (match.Entry is { } loaded)
                changedWords[loaded.Record.ProposalId.Value] = loaded.ChangedWords;
        var cards = new CardReader(database, project, meta, ReadStandings, mine =>
        {
            ReadStandings(openHeaders.Select(header => header.ProposalId.Value));
            return openHeaders.Where(other =>
                {
                    var otherId = other.ProposalId.Value;
                    if (unreadableIds.Contains(otherId)) return false;
                    if (!changedWords.TryGetValue(otherId, out var words))
                    {
                        var otherEntry = TryLoadEntry(repository, other.ProposalId, unreadable, unreadableIds);
                        words = otherEntry?.ChangedWords;
                        changedWords[otherId] = words;
                    }
                    if (words is null) return false;
                    return words.Overlaps(mine) || ScopeWords(standings[otherId]?.Record).Any(mine.Contains);
                })
                .Select(other => other.ProposalId.Value);
        });
        return CommandOutcome<ProposalStandings>.Success(new ProposalStandings(
            new DeferredCards(ordered, item =>
            {
                var id = item.Header.ProposalId.Value;
                if (item.Entry is { } loaded) return loaded;
                if (unreadableIds.Contains(id) || (changedWords.TryGetValue(id, out var knownWords) && knownWords is null))
                    return null;
                var entry = TryLoadEntry(repository, item.Header.ProposalId, unreadable, unreadableIds);
                changedWords[id] = entry?.ChangedWords;
                return entry;
            }, cards.Read),
            setAsideCount) { Unreadable = unreadable });
    }

    private readonly record struct MatchItem(ProposalHeader Header, Entry? Entry, IReadOnlyList<AppliedComposerView>? Made);

    /// <summary>
    /// Reads each Proposal by itself and drops its content once its entry is made. A committed revision is scanned from
    /// its bytes and never built whole, so memory follows the largest stored document and not their number. Writers are not held off, so each
    /// row is read as it stands then, and one discarded since its id was listed is left out.
    /// </summary>
    internal static (List<Entry> Entries, List<UnreadableProposal> Unreadable) LoadEntries(
        ProposalRepository repository, IEnumerable<CanonicalId> ids)
    {
        var entries = new List<Entry>();
        var unreadable = new List<UnreadableProposal>();
        foreach (var id in ids)
        {
            var entry = TryLoadEntry(repository, id, unreadable, unreadableIds: null);
            if (entry is not null) entries.Add(entry);
        }
        return (entries, unreadable);
    }

    private static Entry? TryLoadEntry(ProposalRepository repository, CanonicalId id,
        List<UnreadableProposal>? unreadable, HashSet<string>? unreadableIds)
    {
        // A store that cannot give the content fails the read; only content that cannot be parsed is listed.
        (ProposalRecord Record, ReadOnlyMemory<byte>? Content) read;
        try { read = repository.GetForList(id); }
        catch (KeyNotFoundException) { return null; }
        var record = read.Record;
        if (read.Content is null && record.ProposalJson is null) return null;
        try
        {
            return read.Content is { } content ? Load(record, content.Span) : LoadDraft(record);
        }
        catch (Exception exception) when (Trials.IsUnreadableStoredProposal(exception))
        {
            if (unreadable is not null && (unreadableIds is null || unreadableIds.Add(id.Value)))
                unreadable.Add(new UnreadableProposal(id.Value, record.Label ?? id.Value, ReasonOf(exception),
                    record.DraftName));
            return null;
        }
    }

    // Rows built once when first taken; page offsets track ordered slots so separate calls never duplicate rows.
    private sealed class DeferredCards(MatchItem[] ordered, Func<MatchItem, Entry?> loadEntry,
        Func<(Entry Entry, IReadOnlyList<AppliedComposerView>? Made)[], ProposalCard[]> read) : IDeferredRows<ProposalCard>
    {
        private readonly byte[] _status = new byte[ordered.Length];
        private readonly ProposalCard?[] _cards = new ProposalCard?[ordered.Length];
        private int _unreadableCount;

        public int Count => ordered.Length - _unreadableCount;

        public ProposalCard this[int index]
        {
            get
            {
                var slice = Slice(index, 1);
                return slice.Count > 0 ? slice[0] : throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public IReadOnlyList<ProposalCard> Slice(int offset, int limit) => Slice(offset, limit, out _, out _);

        public IReadOnlyList<ProposalCard> Slice(int offset, int limit, out int nextOffset, out int total)
        {
            var start = Math.Clamp(offset, 0, ordered.Length);
            total = ordered.Length;
            if (limit <= 0 || start >= ordered.Length)
            {
                nextOffset = start;
                return [];
            }
            var index = start;
            var cached = 0;
            var toBuild = new List<(int Index, Entry Entry, IReadOnlyList<AppliedComposerView>? Made)>();
            while (index < ordered.Length && cached + toBuild.Count < limit)
            {
                if (_status[index] == 2) { index++; continue; }
                if (_status[index] == 1) { cached++; index++; continue; }
                var entry = loadEntry(ordered[index]);
                if (entry is null)
                {
                    _status[index] = 2;
                    _unreadableCount++;
                }
                else
                {
                    toBuild.Add((index, entry, ordered[index].Made));
                }
                index++;
            }
            if (toBuild.Count > 0)
            {
                var built = read(toBuild.Select(item => (item.Entry, item.Made)).ToArray());
                for (var i = 0; i < toBuild.Count; i++)
                {
                    var slot = toBuild[i].Index;
                    _cards[slot] = built[i];
                    _status[slot] = 1;
                }
            }
            var result = new List<ProposalCard>(cached + toBuild.Count);
            for (var i = start; i < index; i++)
                if (_status[i] == 1) result.Add(_cards[i]!);
            nextOffset = index;
            return result;
        }

        public IEnumerator<ProposalCard> GetEnumerator() => Slice(0, ordered.Length).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // What rows share: today's numbers and the Baseline's correctness are read once, when a row first needs them.
    private sealed class CardReader(MotifDatabase database, ProjectLocator project,
        Func<string, ProposalMetaView> meta,
        Func<IEnumerable<string>, IReadOnlyDictionary<string, Trials.TrialRead?>> readStandings,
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
            var standings = readStandings(rows.Select(row => row.Entry.Record.ProposalId.Value));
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

    private static bool HasStatus(ProposalHeader header, string status) => status == "draft"
        ? header.DraftName is not null
        : header.DraftName is null && header.Status == status;

    private static bool IsPendingDraft(ProposalHeader header) => header.IsPendingChanges && header.DraftName is not null;

    private static bool IsSetAside(ProposalHeader header) => header.DraftName is null &&
        header.Status is not (ManifestStatus.Proposed or ManifestStatus.Deferred);

    private static string LabelOf(ProposalHeader header) =>
        header.Label ?? (IsPendingDraft(header) ? "Your changes" : header.ProposalId.Value);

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

    private static Entry Load(ProposalRecord record, ReadOnlySpan<byte> content)
    {
        var kinds = new ChangeTally();
        var words = new HashSet<string>(StringComparer.Ordinal);
        var extensions = ProposalJsonParser.ScanForList(content, operation =>
        {
            kinds.Add(ChangeVocabulary.Of(operation));
            words.UnionWith(ProposalCommands.ChangedWords(operation.Extensions));
        });
        return new Entry(record, kinds.Counts(), words, extensions, record.IntentDigest, record.Label);
    }

    // A Draft is built whole: its digest comes from its content, a committed revision has one in its own column.
    private static Entry LoadDraft(ProposalRecord record)
    {
        var draft = JsonSerializer.Deserialize<DraftDocument>(record.ProposalJson!, DraftJsonOptions) ??
            throw new InvalidDataException("Stored Draft content is incomplete.");
        var storedLabel = record.Label;
        // A Draft keeps its label in its own document, as `show` reads it; the record's column is empty until Finalize.
        if (!string.IsNullOrWhiteSpace(draft.Label)) record = record with { Label = draft.Label };
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        return new Entry(record with { ProposalJson = null, ProposalJsonBytes = null }, ChangeKinds(proposal),
            new HashSet<string>(ProposalCommands.ChangedWords(proposal), StringComparer.Ordinal), proposal.Extensions,
            IntentDigest.Compute(proposal), storedLabel);
    }

    // Counts changes by kind, in the order each kind first appears.
    private sealed class ChangeTally
    {
        private readonly List<(ChangeKind Kind, int Count)> _counts = [];
        private readonly Dictionary<string, int> _places = new(StringComparer.Ordinal);

        public void Add(ChangeKind kind)
        {
            if (_places.TryGetValue(kind.Key, out var place))
                _counts[place] = (_counts[place].Kind, _counts[place].Count + 1);
            else
            {
                _places[kind.Key] = _counts.Count;
                _counts.Add((kind, 1));
            }
        }

        public IReadOnlyList<ChangeKindCount> Counts() => _counts
            .Select(item => new ChangeKindTally(item.Kind, item.Count))
            .Select(tally => new ChangeKindCount(tally.Kind.Key, tally.Count, tally.Text)).ToArray();
    }

    private static ProposalGroup GroupOf(ProposalHeader header, TrialStanding? standing)
    {
        if (IsPendingDraft(header)) return ProposalGroup.NotAppliedYet;
        if (IsSetAside(header)) return ProposalGroup.SetAside;
        return standing!.Kind switch
        {
            TrialStandingKind.Current => ProposalGroup.WaitingForYou,
            TrialStandingKind.NotTried => ProposalGroup.NotTried,
            _ => ProposalGroup.NeedsAnotherTry,
        };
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

    // What a row is filtered, ordered and overlapped by, without its document.
    internal sealed class Entry
    {
        public Entry(ProposalRecord record, IReadOnlyList<ChangeKindCount> changeKinds, HashSet<string> changedWords,
            JsonElement? extensions, string? intentDigest, string? storedLabel)
        {
            IntentDigest = intentDigest;
            StoredLabel = storedLabel;
            Record = record;
            ChangeKinds = changeKinds;
            ChangedWords = changedWords;
            Builder = Metadata(extensions, "builtBy");
            Model = Metadata(extensions, "model");
            Question = Metadata(extensions, "question");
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
