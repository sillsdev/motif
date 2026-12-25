using SIL.LCModel;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

// The Black record of a Proposal.
public static partial class ProposalCommands
{
    private static readonly System.Text.RegularExpressions.Regex ItemIdPattern = new(@"^BI-\d+$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Sets the Black record of a Draft or Proposal: the mechanism-ladder rung it uses, with Black's section and every lower
    /// rung tried, or one exemption category with a reason. A Proposal without one is refused at finalize.
    /// </summary>
    public static CommandOutcome<BlackRecordResponse> SetBlackRecord(SetBlackRecordRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                var backlog = new BacklogRepository(database);
                if (string.IsNullOrWhiteSpace(request.ProposalId) || backlog.FindProposal(request.ProposalId) is not { } found)
                    return CommandOutcome<BlackRecordResponse>.Refused(new Refusal(RefusalCodes.ProposalNotFound, FailureReason.NotFound,
                        $"Proposal '{request.ProposalId}' was not found. Use a Draft name or an id that proposals returns.",
                        Fact(("proposalId", request.ProposalId))));
                var id = CanonicalId.Parse(found.ProposalId);
                if (RefusalIfNotYours(repository, id, request.ProposalId, actor) is { } notYours)
                    return CommandOutcome<BlackRecordResponse>.Refused(notYours);

                var (record, problem) = BlackRecords.Parse(request);
                if (record is null)
                    return CommandOutcome<BlackRecordResponse>.Refused(new Refusal(RefusalCodes.ProposalBlackRecordInvalid,
                        FailureReason.InvalidArgument, problem!, Fact(("proposalId", found.ProposalId))));
                if (record.Category == BlackRecords.BugFix)
                {
                    var target = BugFixTarget(backlog, record.Corrects!, found.ProposalId);
                    if (target is null)
                        return CommandOutcome<BlackRecordResponse>.Refused(new Refusal(RefusalCodes.ProposalBlackBugFixTarget,
                            FailureReason.InvalidArgument,
                            $"'{record.Corrects}' is not an applied Proposal of this project, or is this Proposal itself. A bug-fix names " +
                            "the applied Proposal it corrects, by an id that proposals returns with status applied.",
                            Fact(("proposalId", found.ProposalId), ("corrects", record.Corrects))));
                    record = record with { Corrects = target };
                }

                var summary = repository.Get(id);
                if (summary.DraftName is { } draftName && summary.ProposalJson is { } draftJson &&
                    BlackExemptionRefusal(database, project, record, DeserializeDraft(draftJson), found.ProposalId, draftName) is { } violated)
                    return CommandOutcome<BlackRecordResponse>.Refused(violated);

                repository.SetBlackJson(id, BlackRecords.Write(record));
                return CommandOutcome<BlackRecordResponse>.Success(new BlackRecordResponse(found.ProposalId, record,
                    $"Recorded for {found.ProposalId}: {BlackRecords.Describe(record)}."));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<BlackRecordResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
        });
    }

    // The applied Proposal a bug-fix corrects, or null.
    private static string? BugFixTarget(BacklogRepository backlog, string corrects, string ownId)
    {
        var proposal = backlog.FindProposal(corrects);
        return proposal is { } other && !string.Equals(other.ProposalId, ownId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(other.Status, ManifestStatus.Applied, StringComparison.Ordinal) ? other.ProposalId : null;
    }

    private static Refusal? BlackExemptionRefusal(MotifDatabase database, ProjectLocator project, BlackRecordView record,
        DraftDocument draft, string proposalId, string draftName)
    {
        var (lists, environments, stems, morphTypes) = ExemptionLookups(database, project, record, draft);
        if (BlackRecords.FirstViolation(record, draft, lists, environments, stems, morphTypes) is not { } violation) return null;
        var message =
            $"Draft '{draftName}' states that the mechanism ladder does not apply ({record.Category}), but operation " +
            $"{violation.OperationId} ({violation.Title}, {violation.Kind}) breaks that: {violation.Rule}. State the Mechanism record " +
            $"with 'proposal black {proposalId} --rung <1-{BlackRecords.Rungs}> --section <Black section> --tried <rung>:<why it failed>', " +
            "or move that operation to its own Proposal.";
        var facts =
            Fact(("draftName", draftName), ("proposalId", proposalId), ("operationId", violation.OperationId),
                ("operationKind", violation.Kind), ("category", record.Category));
        return record.Category == BlackRecords.BugFix
            ? new Refusal(RefusalCodes.ProposalBlackBugFixCreates, FailureReason.Refused, message, facts)
            : new Refusal(RefusalCodes.ProposalBlackExemptionViolated, FailureReason.Refused, message, facts);
    }

    // Reads list ownership, environment patterns, and stem form/morph-type ownership in one cache open.
    private static (BlackRecords.GrammarListLookup? Lists, BlackRecords.EnvironmentTextLookup? Environments,
        BlackRecords.StemLookup? Stems, BlackRecords.StemLookup? MorphTypes) ExemptionLookups(
        MotifDatabase database, ProjectLocator project, BlackRecordView record, DraftDocument draft)
    {
        var needLists = BlackRecords.NeedsListOwnership(draft);
        var needEnvs = record.Kind == BlackRecords.NotApplicable && record.Category == BlackRecords.Cleanup &&
            BlackRecords.NeedsEnvironmentLookup(draft);
        var needStems = record.Kind == BlackRecords.NotApplicable &&
            record.Category != BlackRecords.BugFix && record.Category != BlackRecords.Cleanup &&
            BlackRecords.NeedsStemLookup(draft);
        if (!needLists && !needEnvs && !needStems) return (null, null, null, null);
        try
        {
            // The saved project answers when no Baseline has been captured or the project changed since.
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            return ProjectReadCache.ReadCurrent(project, baseline, File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks,
                (cache, _) =>
                {
                    var (forms, types) = needStems ? StemOwnership(cache, draft) : ((BlackRecords.StemLookup?)null, (BlackRecords.StemLookup?)null);
                    return (
                        needLists ? ListOwnership(cache, draft) : null,
                        needEnvs ? EnvironmentTexts(cache, draft) : null,
                        forms,
                        types);
                });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LcmInitializationException)
        {
            return (needLists ? _ => null : null, needEnvs ? _ => null : null,
                needStems ? _ => null : null, needStems ? _ => null : null);
        }
    }

    private static (BlackRecords.StemLookup Forms, BlackRecords.StemLookup MorphTypes) StemOwnership(LcmCache cache, DraftDocument draft)
    {
        var objects = cache.ServiceLocator.ObjectRepository;
        var resolvedForms = new Dictionary<Guid, bool?>();
        var resolvedTypes = new Dictionary<Guid, bool?>();
        void ResolveForm(string? id)
        {
            if (id is null || !CanonicalId.TryParse(id, out var canonical)) return;
            var guid = canonical.ToGuid();
            if (resolvedForms.ContainsKey(guid) || !objects.TryGetObject(guid, out var item)) return;
            resolvedForms[guid] = item switch
            {
                IMoStemAllomorph => true,
                IMoForm => false,
                _ => null,
            };
        }
        void ResolveMorphType(string? id)
        {
            if (id is null || !CanonicalId.TryParse(id, out var canonical)) return;
            var guid = canonical.ToGuid();
            if (resolvedTypes.ContainsKey(guid) || !objects.TryGetObject(guid, out var item)) return;
            resolvedTypes[guid] = item is IMoMorphType morphType
                ? SIL.Motif.Runner.Operations.MorphTypeEditSafety.IsStemType(morphType)
                : null;
        }
        foreach (var operation in draft.Operations)
        {
            if (operation.Kind.StartsWith("grammar/moForm/", StringComparison.Ordinal))
            {
                ResolveForm(operation.Target);
                ResolveMorphType(BlackRecords.MorphTypeId(operation));
            }
            else if (operation.Kind is "lexical/lexEntry/createLexemeForm" or "lexical/lexEntry/createAlternateForms")
            {
                ResolveMorphType(BlackRecords.MorphTypeId(operation));
            }
        }
        return (
            id => CanonicalId.TryParse(id, out var canonical) && resolvedForms.TryGetValue(canonical.ToGuid(), out var isStem) ? isStem : null,
            id => CanonicalId.TryParse(id, out var canonical) && resolvedTypes.TryGetValue(canonical.ToGuid(), out var isStem) ? isStem : null);
    }

    private static BlackRecords.EnvironmentTextLookup EnvironmentTexts(LcmCache cache, DraftDocument draft)
    {
        var environments = cache.ServiceLocator.GetInstance<IPhEnvironmentRepository>();
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var operation in draft.Operations)
        {
            var id = BlackRecords.EnvironmentMemberId(operation);
            if (id is null || resolved.ContainsKey(id) || !CanonicalId.TryParse(id, out var canonical)) continue;
            resolved[id] = environments.TryGetObject(canonical.ToGuid(), out var environment)
                ? environment.StringRepresentation?.Text
                : null;
        }
        return id => resolved.TryGetValue(id, out var text) ? text : null;
    }

    private static BlackRecords.GrammarListLookup ListOwnership(LcmCache cache, DraftDocument draft)
    {
        var morphology = cache.LangProject.MorphologicalDataOA;
        var grammarLists = new[] { morphology?.ProdRestrictOA?.Guid, cache.LangProject.PartsOfSpeechOA?.Guid }
            .OfType<Guid>().ToHashSet();
        var possibilities = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>();
        var resolved = new Dictionary<string, bool?>(StringComparer.Ordinal);
        foreach (var operation in draft.Operations.Where(operation => operation.Target is not null))
        {
            var id = operation.Target!;
            if (resolved.ContainsKey(id) || !CanonicalId.TryParse(id, out var canonical)) continue;
            var guid = canonical.ToGuid();
            if (grammarLists.Contains(guid)) resolved[id] = true;
            else if (possibilities.TryGetObject(guid, out var possibility)) resolved[id] = grammarLists.Contains(possibility.OwningList.Guid);
            else if (cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var other)) resolved[id] = other is ICmPossibilityList ? false : null;
        }
        return id => resolved.TryGetValue(id, out var owned) ? owned : null;
    }

    // Finalize's Black check: the record must exist, and a stated exemption must fit the operations.
    private static Refusal? BlackRefusal(MotifDatabase database, ProjectLocator project, ProposalRepository repository,
        ProposalRecord draftRecord, DraftDocument draft, out BlackRecordView? record)
    {
        var storedJson = repository.GetBlackJson(draftRecord.ProposalId);
        record = BlackRecords.Read(storedJson);
        if (record is null)
            return new Refusal(RefusalCodes.ProposalBlackRecordMissing, FailureReason.InvalidArgument,
                $"Draft '{draftRecord.DraftName}' cannot be finalized without a Black record: either the rung of the mechanism ladder " +
                "it uses, citing Black's section and each lower rung tried, or one exemption (bug-fix, cleanup, lexicon, senses, glosses, " +
                $"guide) with a reason. Set it with 'proposal black {draft.ProposalId} --rung <1-{BlackRecords.Rungs}> --section <section> " +
                $"--tried <rung>:<why it failed>' or 'proposal black {draft.ProposalId} --not-applicable <category> --reason <line>', " +
                "then finalize again.",
                Fact(("draftName", draftRecord.DraftName), ("proposalId", draft.ProposalId)));
        return BlackExemptionRefusal(database, project, record, draft, draft.ProposalId, draftRecord.DraftName ?? "");
    }

    // Resolves or files a Backlog item after a successful finalize.
    private static (string ItemId, bool Filed)? TrackInBacklog(MotifDatabase database, ProposalRepository repository,
        ProposalRecord draftRecord, DraftDocument draft, BlackRecordView black)
    {
        var backlog = new BacklogRepository(database);
        var by = repository.CreatorOf(draftRecord.ProposalId) ?? "motif";
        var tried = BlackRecords.TriedRungs(black);
        var resolved = backlog.LinksOf(draftRecord.ProposalId.Value)
            .Where(link => link.Kind == BacklogLinkKinds.Resolves && link.ClearedUtc is null)
            .Select(link => backlog.Get(link.Ref)).OfType<BacklogItemRow>().ToList();
        if (resolved.Count > 0)
        {
            if (black.Kind == BlackRecords.Mechanism)
                foreach (var item in resolved.Where(item => item.ClosedKind is null)) backlog.SetLadder(item.ItemId, black.Rung, tried, by);
            return (resolved[0].ItemId, false);
        }
        var effect = ChangeVocabulary.Summary(draft.Operations);
        var created = backlog.AddResolvedBy(new BacklogRepository.NewItem(draft.Label!.Trim(), $"{effect}. {BlackRecords.Describe(black)}.", null, null,
            [], null, black.Rung, false, null, null, by, null, black.Section is null ? null : [$"Black {black.Section}"]), tried,
            draftRecord.ProposalId.Value);
        return (created.ItemId, true);
    }
}
