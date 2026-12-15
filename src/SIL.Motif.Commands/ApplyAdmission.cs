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

    /// <summary>What the Proposal's own operations, Answers and evidence say.</summary>
    Content = 2,

    All = Standing | Content,
}

/// <summary>What one Apply door knows about the Proposal it asks about; the operations are read only if a rule needs them.</summary>
/// <param name="Database">The project's store.</param>
/// <param name="Project">The project the Proposal is applied to.</param>
/// <param name="ProposalId">The Proposal asked about.</param>
/// <param name="Operations">The operations as the door sees them: a Draft's composed content or a finalized envelope.</param>
/// <param name="Agent">Whether an agent is the actor; a person is never refused the agent-only rules.</param>
/// <param name="IsPendingChanges">Whether the Proposal is the FieldWorks save boundary's pending changes, which names the command a person runs.</param>
/// <param name="Applied">Whether the store already records the Proposal as applied, so its content rules no longer judge it.</param>
/// <param name="Record">The stored Proposal, where the door has read it.</param>
/// <param name="Envelope">The finalized envelope, for the rules that read Answers; null where a door has none.</param>
/// <param name="Attribution">Who applies and how; null where the door has no attribution to judge.</param>
internal sealed record ApplyAdmissionContext(MotifDatabase Database, ProjectLocator Project, CanonicalId ProposalId,
    Func<IReadOnlyList<OperationEnvelope>> Operations, bool Agent, bool IsPendingChanges = false, bool Applied = false,
    ProposalRecord? Record = null, Proposal? Envelope = null, ApplyAttribution? Attribution = null);

/// <summary>
/// The one ordered list of rules that decide whether a Proposal may be applied by this actor now, so the Apply doors
/// and Review cannot answer differently. The first refusal wins, so the order is part of what an agent sees.
/// </summary>
internal static class ApplyAdmission
{
    private sealed record Rule(string Name, ApplyAdmissionPhase Phase, bool SkipsAppliedProposal, Func<ApplyAdmissionContext, Refusal?> Check);

    private static readonly Rule[] Rules =
    [
        new("pending-changes", ApplyAdmissionPhase.Standing, false, OtherPendingChanges),
        new("person-approvals", ApplyAdmissionPhase.Content, true, PersonApprovals),
        new("uncited", ApplyAdmissionPhase.Content, true, Uncited),
        new("retire-approved", ApplyAdmissionPhase.Content, true, RetireApproved),
        new("missing-guide", ApplyAdmissionPhase.Content, true, MissingGuide),
        new("answers-held-by-trial", ApplyAdmissionPhase.Content, true, AnswersHeldByTrial),
        new("receipt-matches", ApplyAdmissionPhase.Content, false, ReceiptMatches),
        new("autonomous-trial-green", ApplyAdmissionPhase.Content, true, AutonomousTrialGreen),
    ];

    /// <summary>The rules in the order they run, by name.</summary>
    internal static IReadOnlyList<string> RuleNames => [.. Rules.Select(rule => rule.Name)];

    /// <summary>The first refusal among the rules of <paramref name="phases"/>, in list order, or null when the Proposal may be applied.</summary>
    internal static Refusal? Check(ApplyAdmissionContext context, ApplyAdmissionPhase phases = ApplyAdmissionPhase.All)
    {
        foreach (var rule in Rules)
        {
            if ((rule.Phase & phases) == 0 || (rule.SkipsAppliedProposal && context.Applied)) continue;
            if (rule.Check(context) is { } refusal) return refusal;
        }
        return null;
    }

    private static Refusal? AnswersHeldByTrial(ApplyAdmissionContext context) =>
        context.Envelope is null ? null
            : SIL.Motif.Commands.Answers.AnswerStoreWriter.Preflight(context.Database, context.Project, context.ProposalId.Value, context.Envelope);

    private static Refusal? ReceiptMatches(ApplyAdmissionContext context) =>
        context.Attribution?.ReceiptPath is { } receiptPath && context.Record is { } record
            ? TrialReceiptFile.Verify(context.Database, context.Project, record, receiptPath) : null;

    private static Refusal? AutonomousTrialGreen(ApplyAdmissionContext context) =>
        context.Attribution?.Mode == ApplyModes.Autonomous && context.Record is { } record
            ? AutonomousTrialGate.Check(context.Database, context.Project, record, out _) : null;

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
        var seen = new HashSet<string>(StringComparer.Ordinal);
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
        foreach (var operation in draft.Operations)
        {
            var changeId = operation.Extensions is { } ext ? PendingChanges.Property(ext, "changeId") : null;
            if (changeId is not null)
            {
                if (!seen.Add(changeId)) continue;
                var word = provenance.TryGetValue(changeId, out var entry) ? PendingChanges.Property(entry, "word") : null;
                names.Add(string.IsNullOrWhiteSpace(word) ? "change '" + changeId + "'" : "word '" + word + "'");
            }
            else names.Add(operationNames.GetValueOrDefault(operation.OperationId) ??
                "change '" + (operation.Target ?? operation.OperationId) + "'");
        }
        if (names.Count == 0) return null;
        var listed = string.Join(", ", names.Take(3));
        if (names.Count > 3) listed += $" and {names.Count - 3} more";
        var noun = names.Count == 1 ? "change" : "changes";
        var pronoun = names.Count == 1 ? "it" : "them";
        return new Refusal(RefusalCodes.ApplyPendingChanges, FailureReason.Refused,
            $"You have {names.Count} {noun} not applied yet ({listed}). " + (SIL.Motif.Host.CallerIdentity.IsAgent
                ? $"'remove-pending-change --all-agent-staged' removes only changes an agent staged; a person must remove or apply any change a person staged."
                : $"Apply {pronoun} with 'apply --all-pending', or remove {pronoun} with 'remove-pending-change --change-id'."));
    }


    // An agent's Apply is refused a Proposal that holds approvals a person staged and has not applied.
    private static Refusal? PersonApprovals(ApplyAdmissionContext context)
    {
        if (!context.Agent) return null;
        var kinds = context.Operations().Where(ProposalCommands.IsApprovalOperation).Select(operation => operation.Kind)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (kinds.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.ApplyPersonApprovalsNeedPerson, FailureReason.Refused,
            $"Proposal {id} holds approvals a person staged and has not applied ({string.Join(", ", kinds)}). " +
            $"An agent does not apply them. Ask the person to run: " +
            (context.IsPendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            Fact(("proposalId", id), ("operationKinds", string.Join(",", kinds))));
    }

    // An agent may not apply a grammar change it staged citing no Guide section.
    private static Refusal? Uncited(ApplyAdmissionContext context)
    {
        if (!context.Agent) return null;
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
            Fact(("proposalId", id), ("operationIds", string.Join(",", uncited.Select(operation => operation.OperationId.Value)))));
    }

    // The approval may have come after the retirement was staged, so an agent never applies it.
    private static Refusal? RetireApproved(ApplyAdmissionContext context)
    {
        if (!context.Agent) return null;
        var operations = context.Operations();
        var project = context.Project;
        var retired = operations.Where(operation => operation.Kind == GuidePatternOperationKinds.Retire && operation.Target is not null)
            .Select(operation => operation.Target!.Value.ToGuid()).Distinct().ToArray();
        if (retired.Length == 0) return null;
        var approved = ProjectReadCache.ReadSaved(project, (_, cache) =>
            GdrPatternReader.Scan(cache).Where(pattern => retired.Contains(pattern.Id) && pattern.Block?.Approval is not null)
                .Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).ToArray());
        if (approved.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.GuidePatternApprovedPersonOnly, FailureReason.Refused,
            $"Proposal {id} retires pattern(s) a person approved ({string.Join(", ", approved)}), so only a person applies it. " +
            "Ask the person to run: " +
            (context.IsPendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            Fact(("proposalId", id), ("patterns", string.Join(",", approved))));
    }
    // A cited section nobody holds and the Proposal does not create is refused.
    private static Refusal? MissingGuide(ApplyAdmissionContext context)
    {
        var operations = context.Operations();
        var project = context.Project;
        var cited = operations.Select(operation => OperationGuideRefs.FromProvenance(operation.Provenance))
            .Where(refs => refs is not null).SelectMany(refs => refs!.Sections).Distinct().ToArray();
        if (cited.Length == 0) return null;
        var created = operations.Where(operation => operation.Kind == GdrSectionOperationKinds.Create && operation.EntityId is not null)
            .Select(operation => operation.EntityId!.Value.ToGuid()).ToHashSet();
        var missing = ProjectReadCache.ReadSaved(project, (_, cache) =>
            cited.Where(guid => !created.Contains(guid) &&
                    GdrSectionLookup.FindSection(cache, CanonicalId.FromGuid(guid).Value) is null)
                .Select(guid => CanonicalId.FromGuid(guid).Value).ToArray());
        if (missing.Length == 0) return null;
        var id = ProposalCommands.NormalizeId(context.ProposalId.Value);
        return new Refusal(RefusalCodes.ApplyGuideSectionMissing, FailureReason.Refused,
            $"Proposal {id} cites Grammar Guide section(s) that no longer exist ({string.Join(", ", missing)}), so nothing was applied. " +
            "Restage the changes citing a section that exists (`guide list --project <fwdata>` lists them), or restore the section first.",
            Fact(("proposalId", id), ("sections", string.Join(",", missing))));
    }

    private static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }
}
