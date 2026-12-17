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

    /// <summary>Reads the list for the named Proposal, or for the pending Draft when no id is given.</summary>
    public static CommandOutcome<ProposalReviewResponse> Read(ProposalReviewRequest request) => Read(request, parserPath: null);

    /// <summary>Reads a Proposal's changes using the caller's selected parser for Trial freshness.</summary>
    public static CommandOutcome<ProposalReviewResponse> Read(ProposalReviewRequest request, string? parserPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        var actor = SIL.Motif.Host.CallerIdentity.Current;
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
        OperationRegistryBootstrap.Initialize();
        using var memoryScope = SIL.Motif.Host.MemoryBudget.Doing("reading the Trial review");
        var repository = new ProposalRepository(database);
        ProposalRecord? record;
        try
        {
            record = proposalId is null
                ? repository.FindPendingChangesDraft()
                : repository.Get(CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId)));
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
                : repository.Get(CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId)));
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
        SIL.Motif.Contract.Model.Proposal? stored = null;
        if (isDraft)
        {
            draft = ProposalCommands.DeserializeDraft(record.ProposalJson!);
            revision = DraftRevision.Compute(record.ProposalJson);
        }
        else
        {
            var (finalized, envelope) = repository.GetFinalized(record.ProposalId);
            draft = ProposalCommands.ToDraftDocument(id, envelope, finalized.Label);
            stored = envelope;
            revision = finalized.IntentDigest!;
            label = finalized.Label;
        }
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var intentDigest = IntentDigest.Compute(proposal);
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

        var ownerOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in drafts)
            foreach (var operation in entry.OperationIds) ownerOf[operation] = entry.Key;
        var edges = OperationDependencyGraph.AllEdges(draft.Operations);
        var members = drafts.ToDictionary(entry => entry.Key, entry => entry.OperationIds.ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var dependsOn = drafts.ToDictionary(entry => entry.Key, entry => edges
            .Where(edge => members[entry.Key].Contains(edge.DependentOperationId))
            .Select(edge => ownerOf.GetValueOrDefault(edge.RequiredOperationId))
            .OfType<string>().Where(owner => owner != entry.Key).Distinct(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);

        var grammar = OrderGrammar(drafts.Where(entry => entry.Change is null).ToList(), dependsOn, position);
        var words = drafts.Where(entry => entry.Change is not null)
            .OrderBy(entry => entry.Change!.Word, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal).ToList();

        // Headwords and readiness read the saved project through one copy.
        using var saved = new SavedProjectRead(project);
        string? savedProjectNotice = null;
        var headwords = grammar.Count == 0 ? new Dictionary<string, string>(StringComparer.Ordinal)
            : ReviewHeadwords.Of(saved, [.. draft.Operations.Where(operation => grammar.Any(entry =>
                entry.OperationIds.Contains(operation.OperationId)))], out savedProjectNotice);
        var retirement = isDraft && !isPending ? ReadRetirement(database, project, id) : null;
        var entries = new List<ReviewEntry>();
        foreach (var item in grammar.Concat(words))
        {
            var itemMembers = members[item.Key];
            var operations = draft.Operations.Where(operation => itemMembers.Contains(operation.OperationId))
                .ToArray();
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
                    trial?.DryRun?.Effects.Where(effect => effect.OperationIds.Any(itemMembers.Contains))
                        .ToArray() ?? [],
                    retirement is not null && item.Composer == "RetireAllomorph" ? retirement.AffectedReadings : [],
                    retirement is not null && item.Composer == "RetireAllomorph" ? retirement.Parts : [])
                { Citations = citations });
        }

        var readiness = ReadinessOf(database, project, record, stored ?? proposal, trialRead, actor, parserPath, saved, ref savedProjectNotice);
        return new ProposalReviewResponse(id, intentDigest, revision, entries, trial, readiness, fits, entries.Count(entry => entry.LookedAt))
        {
            Label = label,
            EvidenceDigest = evidenceDigest,
            IsDraft = isDraft,
            DraftName = record.DraftName,
            IsPendingChanges = isPending,
            SavedProjectNotice = savedProjectNotice,
        };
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
        ProposalRecord record, SIL.Motif.Contract.Model.Proposal content, Trials.TrialRead? trial, Actor actor, string? parserPath,
        SavedProjectRead saved, ref string? notice)
    {
        if (trial is null) return null;
        var manifest = record.DraftName is null
            ? ProposalRecordMapping.ToManifest(record)
            : new ManifestDocument
            {
                ProposalId = record.ProposalId.Value,
                Status = record.Status,
                CurrentIntentDigest = IntentDigest.Compute(content),
                Anchor = ProposalCommands.BoundDryRunOf(trial)?.Anchor,
            };
        try
        {
            return ApplyAuthorization.Evaluate(database, project, record, content, manifest, actor, parserPath, trial,
                ApplyAdmissionPhase.Readiness, saved).ToProjection(false);
        }
        catch (ProjectSavingException)
        {
            // A rule that cannot be evaluated never reads as ready.
            const string reason = "The saved project could not be read (FieldWorks may be saving it), so its Guide sections were not checked. Review again in a moment.";
            notice ??= reason;
            var partial = ApplyAuthorization.Evaluate(database, project, record, content, manifest, actor, parserPath, trial,
                ApplyAdmissionPhase.Standing).ToProjection(false);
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

    // Declared dependencies decide order; first operation position keeps the rest in authored order.
    private static List<EntryDraft> OrderGrammar(List<EntryDraft> grammar,
        Dictionary<string, string[]> dependsOn, Dictionary<string, int> position)
    {
        var ordered = new List<EntryDraft>();
        var remaining = grammar.OrderBy(entry => entry.OperationIds.Min(operation => position[operation])).ToList();
        while (remaining.Count > 0)
        {
            var ready = remaining.FirstOrDefault(entry => dependsOn[entry.Key]
                .All(required => ordered.Any(done => done.Key == required) ||
                    remaining.All(other => other.Key != required))) ?? remaining[0];
            ordered.Add(ready);
            remaining.Remove(ready);
        }
        return ordered;
    }

    private static string ContentDigest(IReadOnlyList<DraftOperation> operations)
    {
        var json = JsonSerializer.Serialize(operations.Select(operation =>
        {
            var placement = operation.Placement is { } p ? new { p.After, p.Before } : null;
            // Provenance joins the digest only when present, so an uncited entry keeps its digest.
            return operation.Provenance.Count == 0
                ? (object)new
                {
                    operation.OperationId, operation.Kind, operation.EntityId, operation.Target, placement,
                    operation.DependsOn, operation.After, operation.Extensions,
                }
                : new
                {
                    operation.OperationId, operation.Kind, operation.EntityId, operation.Target, placement,
                    operation.DependsOn, operation.After, operation.Extensions, operation.Provenance,
                };
        }), OperationJson);
        return IntentDigest.Sha256Of(CanonicalJson.CanonicalizeToUtf8(json));
    }

    private static IEnumerable<string> OperationIdsOf(JsonElement provenance) =>
        provenance.TryGetProperty("operationIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!)
            : [];

    private sealed record EntryDraft(
        string Key, string Title, string[] OperationIds, PendingChange? Change, string? Composer);
}
