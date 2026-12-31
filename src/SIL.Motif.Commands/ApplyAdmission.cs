using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Which of the admission rules a caller asks for; a door may stop after the first group to keep its own checks between.</summary>
[Flags]
internal enum ApplyAdmissionPhase
{
    /// <summary>What stands in the store whatever the Proposal holds.</summary>
    Standing = 1,

    /// <summary>What the Proposal's own operations and Answers say.</summary>
    Content = 2,

    /// <summary>What the actor's attribution adds: the receipt it names and the autonomous Trial gate.</summary>
    Attributed = 4,

    /// <summary>What Review shows: every rule a person's Apply would meet before any attribution is read.</summary>
    Readiness = Standing | Content,

    All = Standing | Content | Attributed,
}

/// <summary>What one Apply door knows about the Proposal it asks about; the operations are read only if a rule needs them.</summary>
/// <param name="Database">The project's store.</param>
/// <param name="Project">The project the Proposal is applied to.</param>
/// <param name="ProposalId">The Proposal asked about.</param>
/// <param name="Operations">The operations as the door sees them: a Draft's composed content or a finalized envelope.</param>
/// <param name="Actor">Who applies; a person is never refused the agent-only rules.</param>
/// <param name="IsPendingChanges">Whether the Proposal is the FieldWorks save boundary's pending changes, which names the command a person runs.</param>
/// <param name="Applied">Whether the store already records the Proposal as applied, so its content rules no longer judge it.</param>
/// <param name="Record">The stored Proposal, where the door has read it.</param>
/// <param name="Envelope">The finalized envelope, for the rules that read Answers; null where a door has none.</param>
/// <param name="Attribution">Who applies and how; the Attributed rules refuse to run without it.</param>
/// <param name="Saved">The saved project a door already holds open, so the rules do not load it again.</param>
/// <param name="Cache">An already-loaded cache held by the caller, so the rules do not load the project again.</param>
/// <param name="DeferProjectReads">Skips rules that read the project when the caller reruns them right after opening it.</param>
/// <param name="OnTrialGateChecked">Receives the waiver, Trial verdict, and gate stop when the autonomous Trial gate runs.</param>
internal sealed record ApplyAdmissionContext(MotifDatabase Database, ProjectLocator Project, CanonicalId ProposalId,
    Func<IReadOnlyList<OperationEnvelope>> Operations, Actor Actor, bool IsPendingChanges = false, bool Applied = false,
    ProposalRecord? Record = null, Proposal? Envelope = null, ApplyAttribution? Attribution = null,
    SavedProjectRead? Saved = null, SIL.LCModel.LcmCache? Cache = null, bool DeferProjectReads = false,
    Action<SIL.Motif.Model.Receipts.TrialGateWaiver?, (string JobId, string Gate)?, AutonomousTrialGate.GateStop?>? OnTrialGateChecked = null)
{
    // A door that holds the saved project open for other reads shares it; otherwise a rule loads its own copy.
    internal T ReadSavedProject<T>(Func<SIL.LCModel.LcmCache, T> read)
    {
        if (Cache is { } loaded) return read(loaded);
        if (Saved is { } shared) return shared.Read((_, cache) => read(cache));
        return ProjectReadCache.ReadSaved(Project, (_, cache) => read(cache));
    }
}

/// <summary>
/// The one ordered list of rules that decide whether a Proposal may be applied by this actor now, so the Apply doors
/// and Review cannot answer differently. The first refusal wins, so the order is part of what an agent sees.
/// </summary>
internal static class ApplyAdmission
{
    private sealed record Rule(string Name, ApplyAdmissionPhase Phase, bool SkipsAppliedProposal,
        Func<ApplyAdmissionContext, Refusal?> Check, bool ReadsProject = false);

    private static readonly Rule[] Rules =
    [
        new("pending-changes", ApplyAdmissionPhase.Standing, false, OtherPendingChanges),
        new("person-approvals", ApplyAdmissionPhase.Content, true, PersonApprovals),
        new("text-selected", ApplyAdmissionPhase.Content, true, TextSelected),
        new("text-delete-person", ApplyAdmissionPhase.Content, true, TextDeletePerson, ReadsProject: true),
        new("uncited", ApplyAdmissionPhase.Content, true, Uncited),
        new("retire-approved", ApplyAdmissionPhase.Content, true, RetireApproved, ReadsProject: true),
        new("missing-guide", ApplyAdmissionPhase.Content, true, MissingGuide, ReadsProject: true),
        new("answers-held-by-trial", ApplyAdmissionPhase.Content, true, AnswersHeldByTrial),
        new("autonomous-trial-green", ApplyAdmissionPhase.Attributed, true, AutonomousTrialGreen),
    ];

    /// <summary>The rules in the order they run, by name.</summary>
    internal static IReadOnlyList<string> RuleNames => [.. Rules.Select(rule => rule.Name)];

    /// <summary>The first refusal among the rules of <paramref name="phases"/>, in list order, or null when the Proposal may be applied.</summary>
    internal static Refusal? Check(ApplyAdmissionContext context, ApplyAdmissionPhase phases)
    {
        foreach (var rule in Rules)
        {
            if ((rule.Phase & phases) == 0 || (rule.SkipsAppliedProposal && context.Applied)) continue;
            if (context.DeferProjectReads && rule.ReadsProject) continue;
            if (rule.Check(context) is { } refusal) return refusal;
        }
        return null;
    }

    /// <summary>True when a content rule deferred by <see cref="ApplyAdmissionContext.DeferProjectReads"/> would read the project.</summary>
    internal static bool NeedsProjectReads(IReadOnlyList<OperationEnvelope> operations, Actor actor) =>
        (actor.IsAgent && (RetiredPatternTargets(operations).Length > 0 ||
            TextDeletionSelections.Targets(operations).Count > 0)) ||
        CitedGuideSections(operations).Length > 0;

    /// <summary>Runs the content rules that read the saved project against the caller's already-loaded cache.</summary>
    internal static Refusal? CheckProjectReads(ApplyAdmissionContext context)
    {
        foreach (var rule in Rules)
        {
            if (!rule.ReadsProject || (rule.SkipsAppliedProposal && context.Applied)) continue;
            if (rule.Check(context) is { } refusal) return refusal;
        }
        return null;
    }

    private static Refusal? AnswersHeldByTrial(ApplyAdmissionContext context) =>
        context.Envelope is null ? null
            : SIL.Motif.Commands.Answers.AnswerStoreWriter.Preflight(context.Database, context.Project, context.ProposalId.Value, context.Envelope);

    // Asking for these rules without attribution fails loudly rather than skipping the gate.
    private static (ApplyAttribution Attribution, ProposalRecord Record) Attributed(ApplyAdmissionContext context) =>
        (context.Attribution ?? throw new InvalidOperationException("The attributed rules need the door's attribution."),
            context.Record ?? throw new InvalidOperationException("The attributed rules need the stored Proposal."));

    private static Refusal? AutonomousTrialGreen(ApplyAdmissionContext context)
    {
        var (_, record) = Attributed(context);
        if (!context.Actor.IsAgent) return null;
        AutonomousTrialGate.GateStop? stop = null;
        var refusal = AutonomousTrialGate.Check(context.Database, context.Project, record, out var waived,
            out var checkedTrial, live: context.Cache, onStop: value => stop = value);
        context.OnTrialGateChecked?.Invoke(waived, checkedTrial, stop);
        return refusal;
    }

    private static Refusal? OtherPendingChanges(ApplyAdmissionContext context)
    {
        var database = context.Database;
        var proposalId = context.ProposalId;
        var pending = new ProposalRepository(database).FindPendingChangesDraft();
        if (pending is null || pending.ProposalId == proposalId) return null;
        var draft = JsonSerializer.Deserialize<DraftDocument>(pending.ProposalJson!,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("The pending Draft has no content.");
        var names = new List<string>();
        var changeIds = new List<string>();
        var removable = new List<string>();
        var deletes = new List<string>();
        var provenance = draft.ComposerProvenance
            .Where(item => PendingChanges.Property(item, "changeId") is not null)
            .GroupBy(item => PendingChanges.Property(item, "changeId")!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var operationNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in draft.ComposerProvenance)
        {
            if (!entry.TryGetProperty("operationIds", out var ids) || ids.ValueKind != JsonValueKind.Array) continue;
            var input = entry.TryGetProperty("input", out var value) ? value : default;
            var label = PendingChanges.Property(input, "pendingName");
            if (label is null) continue;
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String) operationNames[id.GetString()!] = label;
        }
        var sections = GuideSectionNames(context, draft.Operations.Where(operation => ChangeId(operation) is null &&
            !operationNames.ContainsKey(operation.OperationId)).Select(operation => operation.Target));
        var looseNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in draft.Operations)
        {
            if (ChangeId(operation) is { } changeId)
            {
                if (changeIds.Contains(changeId)) continue;
                changeIds.Add(changeId);
                var word = provenance.TryGetValue(changeId, out var entry) ? PendingChanges.Property(entry, "word") : null;
                var what = operation.Kind?.StartsWith("scripture/source/", StringComparison.Ordinal) == true
                    ? "Source '" : "word '";
                names.Add(string.IsNullOrWhiteSpace(word) ? "change '" + changeId + "'" : what + word + "'");
                continue;
            }
            (OperationDependencyGraph.IsCascadingDelete(operation.Kind ?? "") ? deletes : removable).Add(operation.OperationId);
            // Operations that read the same are one change to the person, as a section's edited fields are.
            var name = operationNames.GetValueOrDefault(operation.OperationId) ?? Describe(operation,
                operation.Target is { } target ? sections.GetValueOrDefault(target) : null);
            if (looseNames.Add(name)) names.Add(name);
        }
        if (names.Count == 0) return null;
        var listed = string.Join(", ", names.Take(3));
        if (names.Count > 3) listed += $" and {names.Count - 3} more";
        var noun = names.Count == 1 ? "change" : "changes";
        var pronoun = names.Count == 1 ? "it" : "them";
        var message = $"You have {names.Count} {noun} not applied yet ({listed}).";
        var revision = DraftRevision.Compute(pending.ProposalJson);
        var removeOperations = removable.Count == 0 ? null
            : $"'remove-operations --project <fwdata> --draft {pending.DraftName} {string.Join(' ', removable)}'";
        if (context.Actor.IsAgent)
        {
            if (removeOperations is not null)
                message += $" {removeOperations} removes pending changes that have no change id; Motif records no author " +
                    "for them, so remove only what you staged.";
            if (changeIds.Count > 0)
                message += $" 'remove-pending-change --project <fwdata> --all-agent-staged --expected-revision {revision}' " +
                    "removes only changes an agent staged.";
            message += " A person must remove or apply any change a person staged.";
        }
        else
        {
            var commands = new List<string>();
            // The revision is stale after any removal, so this command comes first.
            if (changeIds.Count > 0)
                commands.Add($"'remove-pending-change --project <fwdata> --change-ids {string.Join(',', changeIds)} " +
                    $"--expected-revision {revision}'");
            if (removeOperations is not null) commands.Add(removeOperations);
            message += $" Apply {pronoun} with 'apply --all-pending'" +
                (commands.Count == 0 ? "." : $", or remove {pronoun} with {string.Join(" and then ", commands)}.");
        }
        if (deletes.Count > 0) message += " No command removes a pending delete; 'apply --all-pending' applies it.";
        return new Refusal(RefusalCodes.ApplyPendingChanges, FailureReason.Refused, message);
    }

    private static string? ChangeId(DraftOperation operation) =>
        operation.Extensions is { } extensions ? PendingChanges.Property(extensions, "changeId") : null;

    private static string Describe(DraftOperation operation, string? section)
    {
        if (operation.Kind == "guide/section/create" && AfterText(operation, "title") is { } title)
            return "Guide section '" + title + "'";
        if (operation.Kind == "guide/pattern/create" && AfterText(operation, "name") is { } pattern)
            return "Guide pattern '" + pattern + "'";
        if (section is not null)
            return (operation.Kind == "guide/section/move" ? "Guide move of " : "Guide edit to ") + section;
        var kind = string.IsNullOrEmpty(operation.Kind) ? "change" : operation.Kind;
        return kind + " '" + (operation.Target ?? operation.OperationId) + "'";
    }

    private static string? AfterText(DraftOperation operation, string property) =>
        operation.After is { } after && after.TryGetValue(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    // The abbreviation of each target that is a Guide section of the saved project; none when it cannot be read.
    private static Dictionary<string, string> GuideSectionNames(ApplyAdmissionContext context, IEnumerable<string?> targets)
    {
        var ids = targets.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ids.Length == 0) return names;
        try
        {
            context.ReadSavedProject(cache =>
            {
                foreach (var id in ids)
                    if (CanonicalId.TryParse(id, out _, out _) &&
                        GdrSectionLookup.FindSection(cache, id)?.Abbreviation.BestAnalysisAlternative?.Text is { Length: > 0 } name)
                        names[id] = name;
                return true;
            });
        }
        // The names are a courtesy; an unreadable project must not replace the refusal that names the ids.
        catch (Exception exception) when (exception is not OperationCanceledException) { }
        return names;
    }

    // An agent's Apply is refused a Proposal that holds approvals a person staged and has not applied.
    private static Refusal? PersonApprovals(ApplyAdmissionContext context)
    {
        if (!context.Actor.IsAgent) return null;
        var kinds = context.Operations().Where(ProposalCommands.IsApprovalOperation).Select(operation => operation.Kind)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (kinds.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.ApplyPersonApprovalsNeedPerson, FailureReason.Refused,
            $"Proposal {id} holds approvals a person staged and has not applied ({string.Join(", ", kinds)}). " +
            $"An agent does not apply them. Ask the person to run: " +
            (context.IsPendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            ProposalCommands.Fact(("proposalId", id), ("operationKinds", string.Join(",", kinds))));
    }

    private static Refusal? TextSelected(ApplyAdmissionContext context) =>
        TextDeletionSelections.Refusal(context.Database, context.Operations());

    // Agents may delete only clean Motif-owned corpus Texts; internal storage stays text.delete-motif-written.
    private static Refusal? TextDeletePerson(ApplyAdmissionContext context)
    {
        if (!context.Actor.IsAgent) return null;
        var targets = TextDeletionSelections.Targets(context.Operations());
        if (targets.Count == 0) return null;
        var (motifWritten, needsPerson) = context.ReadSavedProject(cache =>
        {
            var repository = cache.ServiceLocator.ObjectRepository;
            var all = targets.ToHashSet();
            var blocked = new List<Guid>();
            foreach (var target in targets)
            {
                if (!repository.TryGetObject(target, out var found) || found is not SIL.LCModel.IText text)
                {
                    blocked.Add(target);
                    continue;
                }
                if (MotifGenre.Holds(text) || MotifGenre.Lost(text))
                    return (MotifWritten: (Guid?)target, NeedsPerson: Array.Empty<Guid>());
                var others = all.Where(other => other != target).ToHashSet();
                if (!TextDeletion.Of(cache, text, others).CanAgentDelete)
                    blocked.Add(target);
            }
            return (MotifWritten: (Guid?)null, NeedsPerson: blocked.ToArray());
        });
        if (motifWritten is { } written)
        {
            var textId = CanonicalId.FromGuid(written).Value;
            return new Refusal(RefusalCodes.TextDeleteMotifWritten, FailureReason.Refused,
                $"Motif wrote Text {textId}; withdraw what it records through a word decision " +
                "(`word-decision import`, a `withdrawn` row) instead of deleting it. Nothing was applied.",
                new Dictionary<string, string> { ["text"] = textId });
        }
        if (needsPerson.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        var texts = string.Join(",", needsPerson.Select(text => text.ToString("D")));
        return new Refusal(RefusalCodes.ApplyTextDeleteNeedsPerson, FailureReason.Refused,
            $"Proposal {id} deletes Text {texts}, which only a person applies. Ask the person to run: " +
            (context.IsPendingChanges ? "motif apply --all-pending --project <fwdata>."
                : $"motif apply --proposal {id} --project <fwdata>."),
            ProposalCommands.Fact(("proposalId", id), ("textIds", texts)));
    }

    // An agent may not apply a grammar change it staged citing no Guide section.
    private static Refusal? Uncited(ApplyAdmissionContext context)
    {
        if (!context.Actor.IsAgent) return null;
        var operations = context.Operations();
        var uncited = operations.Where(operation =>
            OperationGuideRefs.FromProvenance(operation.Provenance) is { By: OperationGuideRefs.Agent, Sections.Count: 0 }).ToArray();
        if (uncited.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.ApplyAgentChangesUncited, FailureReason.Refused,
            $"Proposal {id} holds {uncited.Length} grammar change(s) an agent staged without citing a Grammar Guide section " +
            $"({string.Join(", ", uncited.Select(operation => operation.OperationId.Value).Take(5))}). " +
            "An agent does not apply them. Restage them with --guide <section-id>, or ask the person to run: " +
            (context.IsPendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            ProposalCommands.Fact(("proposalId", id), ("operationIds", string.Join(",", uncited.Select(operation => operation.OperationId.Value)))));
    }

    private static Guid[] RetiredPatternTargets(IReadOnlyList<OperationEnvelope> operations) =>
        operations.Where(operation => operation.Kind == GuidePatternOperationKinds.Retire && operation.Target is not null)
            .Select(operation => operation.Target!.Value.ToGuid()).Distinct().ToArray();

    private static Guid[] CitedGuideSections(IReadOnlyList<OperationEnvelope> operations) =>
        operations.Select(operation => OperationGuideRefs.FromProvenance(operation.Provenance))
            .Where(refs => refs is not null).SelectMany(refs => refs!.Sections).Distinct().ToArray();

    // The approval may have come after the retirement was staged, so an agent never applies it.
    private static Refusal? RetireApproved(ApplyAdmissionContext context)
    {
        if (!context.Actor.IsAgent) return null;
        var retired = RetiredPatternTargets(context.Operations());
        if (retired.Length == 0) return null;
        var approved = context.ReadSavedProject(cache =>
            GdrPatternReader.Scan(cache).Where(pattern => retired.Contains(pattern.Id) && pattern.Block?.Approval is not null)
                .Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).ToArray());
        if (approved.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.GuidePatternApprovedPersonOnly, FailureReason.Refused,
            $"Proposal {id} retires pattern(s) a person approved ({string.Join(", ", approved)}), so only a person applies it. " +
            "Ask the person to run: " +
            (context.IsPendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            ProposalCommands.Fact(("proposalId", id), ("patterns", string.Join(",", approved))));
    }

    // A cited section nobody holds and the Proposal does not create is refused.
    private static Refusal? MissingGuide(ApplyAdmissionContext context)
    {
        var operations = context.Operations();
        var cited = CitedGuideSections(operations);
        if (cited.Length == 0) return null;
        var created = operations.Where(operation => operation.Kind == GdrSectionOperationKinds.Create && operation.EntityId is not null)
            .Select(operation => operation.EntityId!.Value.ToGuid()).ToHashSet();
        var missing = context.ReadSavedProject(cache =>
            cited.Where(guid => !created.Contains(guid) &&
                    GdrSectionLookup.FindSection(cache, CanonicalId.FromGuid(guid).Value) is null)
                .Select(guid => CanonicalId.FromGuid(guid).Value).ToArray());
        if (missing.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.ApplyGuideSectionMissing, FailureReason.Refused,
            $"Proposal {id} cites Grammar Guide section(s) that no longer exist ({string.Join(", ", missing)}), so nothing was applied. " +
            "Restage the changes citing a section that exists (`guide list --project <fwdata>` lists them), or restore the section first.",
            ProposalCommands.Fact(("proposalId", id), ("sections", string.Join(",", missing))));
    }
}
