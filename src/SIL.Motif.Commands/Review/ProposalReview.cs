using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Commands.Retirement;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Reads one Proposal's changes as a single ordered list: one entry per composer call or authored word change,
/// each with the operations it owns, what it depends on, and whether a person has looked at it.
/// </summary>
public static class ProposalReview
{
    private static Paired<ParserReading?> PairedToday(ParserReading? today) =>
        new(today, null, today is not null, false, false, null);

    private static readonly JsonSerializerOptions OperationJson = new(JsonSerializerDefaults.Web);

    /// <summary>Reads the list for the named Proposal (or for the pending Draft when no id is given), using the caller's selected parser for Trial freshness.</summary>
    public static CommandOutcome<ProposalReviewResponse> Read(ProposalReviewRequest request, Actor actor, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            request.ProposalId is null ? CommandOutcome<ProposalReviewResponse>.Success(Empty) : CommandOutcome<ProposalReviewResponse>.Refused(ProposalCommands.ProposalLoadRefusal(new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) => Read(database, project, request.ProposalId, actor, parserPath));
    }

    /// <summary>Counts a Proposal's Draft entries using only its Motif store.</summary>
    public static CommandOutcome<ProposalReviewEntryCountResponse> ReadEntryCount(ProposalReviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            request.ProposalId is null ? CommandOutcome<ProposalReviewEntryCountResponse>.Success(new(0)) : CommandOutcome<ProposalReviewEntryCountResponse>.Refused(ProposalCommands.ProposalLoadRefusal(new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) => ReadEntryCount(database, project, request.ProposalId));
    }

    /// <summary>Reads the list inside a store session the caller already holds.</summary>
    public static CommandOutcome<ProposalReviewResponse> Read(
        MotifDatabase database, ProjectLocator project, string? proposalId, Actor actor, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(actor);
        OperationRegistryBootstrap.Initialize();
        using var memoryScope = SIL.Motif.Host.MemoryBudget.Doing("reading the Trial review");
        var repository = new ProposalRepository(database);
        ProposalRecord? record;
        try
        {
            record = proposalId is null
                ? repository.FindPendingChangesDraft()
                : repository.GetWithoutRevisionContent(CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId)));
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            return CommandOutcome<ProposalReviewResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
        if (record is null) return CommandOutcome<ProposalReviewResponse>.Success(Empty);

        try
        {
            return CommandOutcome<ProposalReviewResponse>.Success(Build(database, project, repository, record, actor, parserPath));
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or
                                              NotSupportedException or ContractParseException)
        {
            return CommandOutcome<ProposalReviewResponse>.Refused(new Refusal("review.unreadable",
                FailureReason.StoreInconsistent,
                "This Proposal's changes could not be read as a list: " + exception.Message));
        }
    }

    /// <summary>Counts entries from a store session without reading the live project or calculating fits.</summary>
    public static CommandOutcome<ProposalReviewEntryCountResponse> ReadEntryCount(
        MotifDatabase database, ProjectLocator project, string? proposalId)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        OperationRegistryBootstrap.Initialize();
        var repository = new ProposalRepository(database);
        ProposalRecord? record;
        try
        {
            record = proposalId is null
                ? repository.FindPendingChangesDraft()
                : repository.GetWithoutRevisionContent(CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId)));
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            return CommandOutcome<ProposalReviewEntryCountResponse>.Refused(
                ProposalCommands.ProposalLoadRefusal(exception));
        }
        if (record is null)
            return CommandOutcome<ProposalReviewEntryCountResponse>.Success(new ProposalReviewEntryCountResponse(0));

        try
        {
            var draft = record.DraftName is not null
                ? ProposalCommands.DeserializeDraft(record.ProposalJson!)
                : ReadFinalizedDraft(repository, record);
            return CommandOutcome<ProposalReviewEntryCountResponse>.Success(
                new ProposalReviewEntryCountResponse(CountEntries(draft)));
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or
                                              NotSupportedException or ContractParseException)
        {
            return CommandOutcome<ProposalReviewEntryCountResponse>.Refused(new Refusal("review.unreadable",
                FailureReason.StoreInconsistent,
                "This Proposal's changes could not be read as a list: " + exception.Message));
        }
    }

    /// <summary>The digest a looked-at mark is judged against: the Trial's content and Baseline, or none.</summary>
    public static string EvidenceDigestOf(TrialRecord? trial) => trial is null ? ReviewMarks.NoEvidence
        : IntentDigest.Sha256Of(System.Text.Encoding.UTF8.GetBytes(trial.IntentDigest + "|" +
            JsonSerializer.Serialize(trial.Baseline, MotifJson.CreateOptions())));

    private static ProposalReviewResponse Empty { get; } =
        new("", "", "none", [], null, null, [], 0);

    private static DraftDocument ReadFinalizedDraft(ProposalRepository repository, ProposalRecord record)
    {
        var (finalized, envelope) = repository.GetFinalized(record.ProposalId);
        return ProposalCommands.ToDraftDocument(record.ProposalId.Value, envelope, finalized.Label);
    }

    private static int CountEntries(DraftDocument draft)
    {
        var present = draft.Operations.Select(operation => operation.OperationId).ToHashSet(StringComparer.Ordinal);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var change in PendingChanges.ReadChanges(draft))
        {
            var operations = change.OperationIds.Where(present.Contains).Distinct(StringComparer.Ordinal).ToArray();
            if (operations.Length == 0) continue;
            claimed.UnionWith(operations);
            count++;
        }
        foreach (var provenance in draft.ComposerProvenance)
        {
            if (provenance.ValueKind != JsonValueKind.Object || provenance.TryGetProperty("changeId", out _))
                continue;
            var operations = OperationIdsOf(provenance).Where(present.Contains)
                .Where(operation => !claimed.Contains(operation)).Distinct(StringComparer.Ordinal).ToArray();
            if (operations.Length == 0) continue;
            claimed.UnionWith(operations);
            count++;
        }
        return count + draft.Operations.Count(operation => !claimed.Contains(operation.OperationId));
    }

    private static ProposalReviewResponse Build(MotifDatabase database, ProjectLocator project,
        ProposalRepository repository, ProposalRecord record, Actor actor, string? parserPath)
    {
        var isDraft = record.DraftName is not null;
        var id = record.ProposalId.Value;
        DraftDocument draft;
        string revision;
        string? label = record.Label;
        SIL.Motif.Contract.Model.Proposal proposal;
        string intentDigest;
        if (isDraft)
        {
            draft = ProposalCommands.DeserializeDraft(record.ProposalJson!);
            revision = DraftRevision.Compute(record.ProposalJson);
            proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
            intentDigest = IntentDigest.Compute(proposal);
        }
        else
        {
            var (finalized, envelope) = repository.GetFinalized(record.ProposalId);
            record = finalized;
            draft = ProposalCommands.ToDraftDocument(id, envelope, finalized.Label);
            proposal = envelope;
            intentDigest = finalized.IntentDigest!;
            revision = finalized.IntentDigest!;
            label = finalized.Label;
        }
        var trialRead = Trials.LatestStratifiedReadFor(database, project, id, parserPath);
        var trial = trialRead?.Record;
        var evidenceDigest = EvidenceDigestOf(trial);
        var marks = ReviewMarks.Read(database, id);

        var isPending = record.IsPendingChanges && record.DraftName is not null;
        var snapshot = isPending ? PendingChanges.ReadSnapshot(database, project) : null;
        var changes = snapshot?.Changes ?? PendingChanges.ReadChanges(draft);
        var fits = snapshot?.FitSummary ?? [];

        var present = draft.Operations.Select(operation => operation.OperationId).ToHashSet(StringComparer.Ordinal);
        var position = draft.Operations.Select((operation, index) => (operation.OperationId, index))
            .ToDictionary(item => item.OperationId, item => item.index, StringComparer.Ordinal);
        var drafts = new List<EntryDraft>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var change in changes)
        {
            var operations = change.OperationIds.Where(present.Contains).Distinct(StringComparer.Ordinal).ToArray();
            if (operations.Length == 0) continue;
            claimed.UnionWith(operations);
            drafts.Add(new EntryDraft(change.ChangeId, ChangeVocabulary.WordTitle(change.Word, change.Kind), operations,
                change, null));
        }
        foreach (var provenance in draft.ComposerProvenance)
        {
            if (provenance.ValueKind != JsonValueKind.Object || provenance.TryGetProperty("changeId", out _))
                continue;
            var operations = OperationIdsOf(provenance).Where(present.Contains)
                .Where(operation => !claimed.Contains(operation)).Distinct(StringComparer.Ordinal).ToArray();
            if (operations.Length == 0) continue;
            claimed.UnionWith(operations);
            var composer = PendingChanges.Property(provenance, "composer") ?? "composer";
            var named = provenance.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
                ? PendingChanges.Property(input, "name") : null;
            drafts.Add(new EntryDraft(operations.OrderBy(operation => position[operation]).First(),
                ChangeVocabulary.ComposerTitle(composer, named), operations, null, composer));
        }
        foreach (var operation in draft.Operations.Where(operation => !claimed.Contains(operation.OperationId)))
            drafts.Add(new EntryDraft(operation.OperationId, ChangeVocabulary.Of(operation).Title, [operation.OperationId],
                null, operation.Kind));

        var ownerOf = new Dictionary<string, string>(draft.Operations.Count, StringComparer.Ordinal);
        foreach (var entry in drafts)
            foreach (var operation in entry.OperationIds) ownerOf[operation] = entry.Key;
        var byEntityId = new Dictionary<string, DraftOperation>(StringComparer.Ordinal);
        foreach (var operation in draft.Operations)
        {
            if (operation.EntityId is { } entityId)
                byEntityId[entityId] = operation;
        }
        var dependsOn = EntryDependencies(draft.Operations, ownerOf, drafts.Select(entry => entry.Key), present, byEntityId);
        var opsByEntry = drafts.ToDictionary(entry => entry.Key, _ => new List<DraftOperation>(), StringComparer.Ordinal);
        foreach (var operation in draft.Operations)
        {
            if (ownerOf.TryGetValue(operation.OperationId, out var owner))
                opsByEntry[owner].Add(operation);
        }

        var grammar = OrderGrammar(drafts.Where(entry => entry.Change is null).ToList(), dependsOn, position);
        var words = drafts.Where(entry => entry.Change is not null)
            .OrderBy(entry => entry.Change!.Word, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal).ToList();

        // Headwords and readiness read the saved project through one copy.
        using var saved = new SavedProjectRead(project);
        string? savedProjectNotice = null;
        var headwordOps = grammar.SelectMany(entry => opsByEntry[entry.Key])
            .Where(operation => operation.Target is { } target &&
                (record.Status == ManifestStatus.Applied ||
                    !byEntityId.TryGetValue(target, out var creator) || ReferenceEquals(creator, operation)))
            .ToArray();
        var headwords = headwordOps.Length == 0 ? new Dictionary<string, string>(StringComparer.Ordinal)
            : ReviewHeadwords.Of(saved, headwordOps, out savedProjectNotice);
        var retirement = isDraft && !isPending ? ReadRetirement(database, project, id) : null;
        var dryRunEffects = trial?.DryRun?.Effects;
        var members = dryRunEffects is { Count: > 0 }
            ? drafts.ToDictionary(entry => entry.Key, entry => entry.OperationIds.ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal)
            : null;
        var entries = new List<ReviewEntry>();
        foreach (var item in grammar.Concat(words))
        {
            var operations = opsByEntry[item.Key];
            var digest = ContentDigest(operations);
            var citations = operations
                .Select(operation => SIL.Motif.Contract.Model.OperationCitation.FromProvenance(operation.Provenance))
                .OfType<SIL.Motif.Contract.Model.OperationCitation>()
                .Select(citation => new CitationView(citation.Source, citation.Locator))
                .Distinct().ToArray();
            var lookedAt = marks.TryGetValue(item.Key, out var mark) && mark.ContentDigest == digest &&
                mark.EvidenceDigest == evidenceDigest;
            var ordinal = entries.Count;
            var depends = dependsOn[item.Key];
            if (item.Change is { } change)
                entries.Add(new WordChangeEntry(item.Key, ordinal, item.Title, item.OperationIds, depends, digest,
                    lookedAt, change, fits.FirstOrDefault(fit => fit.ChangeId == change.ChangeId),
                    PairedToday(change.Analyses.FirstOrDefault(analysis => analysis.Touched)?.Reading))
                { Citations = citations });
            else
                entries.Add(new GrammarChangeEntry(item.Key, ordinal, TitleWithHeadword(item, headwords), item.OperationIds, depends, digest,
                    lookedAt, item.Composer!, ChangeVocabulary.Summary(operations),
                    members is null ? [] : dryRunEffects!.Where(effect => effect.OperationIds.Any(members[item.Key].Contains))
                        .ToArray(),
                    retirement is not null && item.Composer == "RetireAllomorph" ? retirement.AffectedReadings : [],
                    retirement is not null && item.Composer == "RetireAllomorph" ? retirement.Parts : [])
                { Citations = citations });
        }

        var readiness = ReadinessOf(database, project, record, proposal, intentDigest, trialRead, actor, parserPath, saved, ref savedProjectNotice);
        return new ProposalReviewResponse(id, intentDigest, revision, entries, trial, readiness, fits, entries.Count(entry => entry.LookedAt))
        {
            Label = label,
            EvidenceDigest = evidenceDigest,
            IsDraft = isDraft,
            DraftName = record.DraftName,
            IsPendingChanges = isPending,
            GateNote = isPending && !actor.IsAgent && DeclaresAGate(project) ? ApplyAuthorizationWords.NoGateJudged : null,
            SavedProjectNotice = savedProjectNotice,
        };
    }

    // A configuration that cannot be read declares nothing here; Apply is where it is refused.
    private static bool DeclaresAGate(ProjectLocator project)
    {
        try { return new ProjectConfigurationReader().Read(project).GateWordSets is not null; }
        catch (ProjectConfigurationException) { return false; }
    }

    // "cat: add a gloss" when the change edits an entry, so a person can find the word without the operation id.
    private static string TitleWithHeadword(EntryDraft item, IReadOnlyDictionary<string, string> headwords)
    {
        var words = item.OperationIds.Select(operation => headwords.GetValueOrDefault(operation))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (words.Length == 0 || words.Any(word => item.Title.Contains(word, StringComparison.Ordinal))) return item.Title;
        var named = words.Length <= 2 ? string.Join(", ", words) : string.Join(", ", words.Take(2)) + $" and {words.Length - 2} more";
        return named + ": " + (item.Title.Length < 2 || char.IsUpper(item.Title[1]) ? item.Title : char.ToLowerInvariant(item.Title[0]) + item.Title[1..]);
    }

    // A Draft has no bound Dry Run yet; the Trial's is what Apply binds, so Review asks as though it were bound.
    private static ReadinessProjection? ReadinessOf(MotifDatabase database, ProjectLocator project,
        ProposalRecord record, SIL.Motif.Contract.Model.Proposal content, string intentDigest, Trials.TrialRead? trial, Actor actor, string? parserPath,
        SavedProjectRead saved, ref string? notice)
    {
        if (trial is null) return null;
        var manifest = record.DraftName is null
            ? ProposalRecordMapping.ToManifest(record)
            : new ManifestDocument
            {
                ProposalId = record.ProposalId.Value,
                Status = record.Status,
                CurrentIntentDigest = intentDigest,
                Anchor = ProposalCommands.BoundDryRunOf(trial)?.Anchor,
            };
        try
        {
            return ApplyAuthorization.Evaluate(database, project, record, content, manifest, actor, parserPath, trial,
                ApplyAdmissionPhase.Readiness, saved, judgeGate: actor.IsAgent || !record.IsPendingChanges)
                .ToProjection(false);
        }
        catch (ProjectSavingException)
        {
            // A rule that cannot be evaluated never reads as ready.
            const string reason = "The saved project could not be read (FieldWorks may be saving it), so its Guide sections were not checked. Review again in a moment.";
            notice ??= reason;
            var partial = ApplyAuthorization.Evaluate(database, project, record, content, manifest, actor, parserPath, trial,
                ApplyAdmissionPhase.Standing, judgeGate: false).ToProjection(false);
            return partial with { IsReady = false, Reasons = [.. partial.Reasons, reason] };
        }
    }

    private static RetirementProposalReviewProjection? ReadRetirement(MotifDatabase database,
        ProjectLocator project, string draftId)
    {
        var response = RetirementProposalReviewQuery.ReadFrom(database, project,
            new ReadRetirementReviewRequest(project.FullFwDataPath, MotifProductVersion.CurrentText, draftId),
            CanonicalId.Parse(draftId));
        return response.Value?.Review;
    }

    // Matches AllEdges (last creator wins, no self-edges) in one O(|ops| + |edges|) pass.
    internal static Dictionary<string, string[]> EntryDependencies(
        IReadOnlyList<DraftOperation> operations,
        IReadOnlyDictionary<string, string> ownerOf,
        IEnumerable<string> entryKeys,
        IReadOnlySet<string>? present = null,
        IReadOnlyDictionary<string, DraftOperation>? byEntityId = null)
    {
        if (present is null)
        {
            var set = new HashSet<string>(operations.Count, StringComparer.Ordinal);
            foreach (var operation in operations) set.Add(operation.OperationId);
            present = set;
        }
        if (byEntityId is null)
        {
            var map = new Dictionary<string, DraftOperation>(StringComparer.Ordinal);
            foreach (var operation in operations)
            {
                if (operation.EntityId is { } entityId)
                    map[entityId] = operation;
            }
            byEntityId = map;
        }

        var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var key in entryKeys)
        {
            lists[key] = [];
            seen[key] = new HashSet<string>(StringComparer.Ordinal);
        }

        foreach (var operation in operations)
        {
            if (!ownerOf.TryGetValue(operation.OperationId, out var dependentOwner))
                continue;

            if (operation.DependsOn.Count > 0)
            {
                foreach (var dependsOnId in operation.DependsOn)
                {
                    if (present.Contains(dependsOnId) &&
                        ownerOf.TryGetValue(dependsOnId, out var requiredOwner) &&
                        requiredOwner != dependentOwner &&
                        seen[dependentOwner].Add(requiredOwner))
                    {
                        lists[dependentOwner].Add(requiredOwner);
                    }
                }
            }

            if (operation.Target is { } target &&
                byEntityId.TryGetValue(target, out var creator) &&
                !ReferenceEquals(creator, operation) &&
                ownerOf.TryGetValue(creator.OperationId, out var creatorOwner) &&
                creatorOwner != dependentOwner &&
                seen[dependentOwner].Add(creatorOwner))
            {
                lists[dependentOwner].Add(creatorOwner);
            }
        }

        return lists.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
    }

    // Declared dependencies decide order; first operation position keeps the rest in authored order.
    internal static List<EntryDraft> OrderGrammar(List<EntryDraft> grammar,
        Dictionary<string, string[]> dependsOn, Dictionary<string, int> position)
    {
        var entries = grammar.OrderBy(entry => entry.OperationIds.Min(operation => position[operation])).ToArray();
        var count = entries.Length;
        var indexByKey = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++) indexByKey[entries[i].Key] = i;

        var inDegree = new int[count];
        var dependents = new List<int>[count];
        for (var i = 0; i < count; i++)
        {
            var seenDeps = new HashSet<int>();
            foreach (var required in dependsOn[entries[i].Key])
            {
                if (!indexByKey.TryGetValue(required, out var requiredIndex) || !seenDeps.Add(requiredIndex))
                    continue;
                inDegree[i]++;
                (dependents[requiredIndex] ??= []).Add(i);
            }
        }

        var ready = new PriorityQueue<int, int>();
        for (var i = 0; i < count; i++)
        {
            if (inDegree[i] == 0) ready.Enqueue(i, i);
        }

        var emitted = new bool[count];
        var nextFallback = 0;
        var ordered = new List<EntryDraft>(count);
        for (var step = 0; step < count; step++)
        {
            int picked;
            if (ready.Count > 0)
            {
                picked = ready.Dequeue();
            }
            else
            {
                while (emitted[nextFallback]) nextFallback++;
                picked = nextFallback;
            }
            emitted[picked] = true;
            ordered.Add(entries[picked]);

            if (dependents[picked] is { } next)
            {
                foreach (var dependent in next)
                {
                    if (emitted[dependent]) continue;
                    inDegree[dependent]--;
                    if (inDegree[dependent] == 0) ready.Enqueue(dependent, dependent);
                }
            }
        }

        return ordered;
    }

    internal static string ContentDigest(IReadOnlyList<DraftOperation> operations)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var writer = new CanonicalDigestWriter(hasher);
        writer.WriteByte((byte)'[');
        for (var i = 0; i < operations.Count; i++)
        {
            if (i > 0) writer.WriteByte((byte)',');
            var operation = operations[i];
            // RFC 8785 order: after, dependsOn, entityId, extensions, kind, operationId, placement, target.
            writer.WriteAscii("{\"after\":"u8);
            writer.WriteRaw(operation.After is null
                ? "null"u8
                : CanonicalJson.CanonicalizeToUtf8(JsonSerializer.Serialize(operation.After, OperationJson)));

            writer.WriteAscii(",\"dependsOn\":"u8);
            if (operation.DependsOn is null)
            {
                writer.WriteAscii("null"u8);
            }
            else
            {
                writer.WriteByte((byte)'[');
                for (var j = 0; j < operation.DependsOn.Count; j++)
                {
                    if (j > 0) writer.WriteByte((byte)',');
                    writer.WriteCanonicalNullableString(operation.DependsOn[j]);
                }
                writer.WriteByte((byte)']');
            }

            writer.WriteAscii(",\"entityId\":"u8);
            writer.WriteCanonicalNullableString(operation.EntityId);

            writer.WriteAscii(",\"extensions\":"u8);
            writer.WriteRaw(operation.Extensions is { } extensions &&
                            extensions.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null
                ? CanonicalizeFragment(extensions.GetRawText())
                : "null"u8);

            writer.WriteAscii(",\"kind\":"u8);
            writer.WriteCanonicalNullableString(operation.Kind);

            writer.WriteAscii(",\"operationId\":"u8);
            writer.WriteCanonicalNullableString(operation.OperationId);

            writer.WriteAscii(",\"placement\":"u8);
            if (operation.Placement is { } placement)
            {
                writer.WriteAscii("{\"after\":"u8);
                writer.WriteCanonicalNullableString(placement.After);
                writer.WriteAscii(",\"before\":"u8);
                writer.WriteCanonicalNullableString(placement.Before);
                writer.WriteByte((byte)'}');
            }
            else
            {
                writer.WriteAscii("null"u8);
            }

            // Provenance joins the digest only when present, so an uncited entry keeps its digest.
            if (operation.Provenance.Count > 0)
            {
                writer.WriteAscii(",\"provenance\":"u8);
                writer.WriteRaw(CanonicalJson.CanonicalizeToUtf8(
                    JsonSerializer.Serialize(operation.Provenance, OperationJson)));
            }

            writer.WriteAscii(",\"target\":"u8);
            writer.WriteCanonicalNullableString(operation.Target);
            writer.WriteByte((byte)'}');
        }
        writer.WriteByte((byte)']');
        writer.Flush();
        return "sha256:" + Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private sealed class CanonicalDigestWriter(IncrementalHash hasher) : IDisposable
    {
        private readonly byte[] _buffer = new byte[16384];
        private int _position;

        public void WriteByte(byte value)
        {
            if (_position == _buffer.Length) Flush();
            _buffer[_position++] = value;
        }

        public void WriteAscii(ReadOnlySpan<byte> bytes) => WriteRaw(bytes);

        public void WriteRaw(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length == 0) return;
            if (_position + bytes.Length <= _buffer.Length)
            {
                bytes.CopyTo(_buffer.AsSpan(_position));
                _position += bytes.Length;
                return;
            }
            Flush();
            if (bytes.Length >= _buffer.Length)
            {
                hasher.AppendData(bytes);
                return;
            }
            bytes.CopyTo(_buffer);
            _position = bytes.Length;
        }

        public void WriteCanonicalNullableString(string? value)
        {
            if (value is null)
            {
                WriteAscii("null"u8);
                return;
            }
            if (!IsPlainJsonAscii(value))
            {
                WriteRaw(CanonicalizeFragment(JsonSerializer.Serialize(value, OperationJson)));
                return;
            }
            WriteByte((byte)'"');
            foreach (var c in value) WriteByte((byte)c);
            WriteByte((byte)'"');
        }

        private static bool IsPlainJsonAscii(ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (c is < ' ' or > '~' or '"' or '\\')
                    return false;
            }
            return true;
        }

        public void Flush()
        {
            if (_position == 0) return;
            hasher.AppendData(_buffer, 0, _position);
            _position = 0;
        }

        public void Dispose() => Flush();
    }

    // jsoncanonicalizer requires an object or array root, so wrap scalar values.
    private static ReadOnlySpan<byte> CanonicalizeFragment(string rawJson)
    {
        var wrapped = CanonicalJson.CanonicalizeToUtf8("[" + rawJson + "]");
        return wrapped.AsSpan(1, wrapped.Length - 2);
    }

    private static IEnumerable<string> OperationIdsOf(JsonElement provenance) =>
        provenance.TryGetProperty("operationIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!)
            : [];

    internal sealed record EntryDraft(
        string Key, string Title, string[] OperationIds, PendingChange? Change, string? Composer);
}
