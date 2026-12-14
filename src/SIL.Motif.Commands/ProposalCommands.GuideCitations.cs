using SIL.LCModel;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    // The verbs besides the typed composers that stage a grammar change and so take --guide.
    private static readonly string[] GuideCitingVerbs =
        ["compose", "compose-batch", "add-set-gloss", "add-delete-lexeme-form", "promote-gloss", "import", "forms transduce"];

    // Not grammar, so never cited: compose-author-text writes corpus text.
    internal static readonly string[] GuideExemptComposers = ["compose-author-text"];

    /// <summary>Whether the command named <paramref name="name"/> stages a grammar change that can cite Guide sections.</summary>
    public static bool CitesGuideSections(string name) =>
        !GuideExemptComposers.Contains(name, StringComparer.Ordinal) &&
        (DraftComposers.ContainsKey(name) || GuideCitingVerbs.Contains(name, StringComparer.Ordinal));

    /// <summary>
    /// What an intent cites: the sections it names, else the call's default. A person's change needs none; an agent's must
    /// resolve at least one. A named section that does not resolve is refused for either caller.
    /// </summary>
    /// <returns>
    /// The references to record on each operation, or <see langword="null"/> when a person cited nothing and none is recorded.
    /// </returns>
    /// <exception cref="AnswerRefusal">An agent cited nothing, or a named section does not resolve.</exception>
    internal static OperationGuideRefs? ResolveGuideCitation(LcmCache cache, IReadOnlyList<string>? perIntent, bool agent,
        IReadOnlyDictionary<string, Guid>? stagedSections = null)
    {
        var named = perIntent ?? GuideCitation.Default;
        var who = agent ? OperationGuideRefs.Agent : OperationGuideRefs.Person;
        if (named is not { Count: > 0 })
        {
            if (!agent) return null;
            throw new AnswerRefusal(RefusalCodes.GuideCiteRequired, FailureReason.InvalidArgument,
                "An agent's grammar change must cite at least one Grammar Guide section, and this one cites none. " +
                "Repeat the call with --guide <section-id>[,<section-id>...] (MCP: the guide argument, or guides on a compose or compose_batch " +
                "row). List the sections with `guide list --project <fwdata>` (MCP: motif_guide_show without id).");
        }
        var sections = new List<Guid>();
        foreach (var id in named)
        {
            // A section the same Draft stages counts: a lane writes the Guide section and the rule together.
            if (GdrSectionLookup.FindSection(cache, id) is null && stagedSections is not null &&
                stagedSections.TryGetValue(id.Trim(), out var stagedGuid))
            {
                if (!sections.Contains(stagedGuid)) sections.Add(stagedGuid);
                continue;
            }
            var section = GdrSectionLookup.FindSection(cache, id) ??
                throw new AnswerRefusal(RefusalCodes.GuideCiteRequired, FailureReason.InvalidArgument,
                    $"No Grammar Guide section is named '{id}', so the change cites no section that resolves. " +
                    "Cite a section that exists: list them with `guide list --project <fwdata>` (MCP: motif_guide_show without id), " +
                    "then repeat the call with --guide <section-id>[,<section-id>...].");
            if (!sections.Contains(section.Guid)) sections.Add(section.Guid);
        }
        return new OperationGuideRefs(who, sections);
    }

    /// <summary>Resolves the call's citation for a verb that stages without composing, opening the project only when it must.</summary>
    internal static OperationGuideRefs? ResolveGuideCitationFor(MotifDatabase database, ProjectLocator project,
        IEnumerable<DraftOperation> draftOperations)
    {
        var agent = IsAgentCall;
        if (!agent && GuideCitation.Default is not { Count: > 0 }) return null;
        using var scope = ComposeProjectScope.Ensure(database, project);
        return ProjectReadCache.ReadSaved(project, (_, cache) => ResolveGuideCitation(cache, null, agent, StagedSections(draftOperations)));
    }

    // The Guide sections a Draft creates, by their section number and canonical id.
    private static Dictionary<string, Guid> StagedSections(IEnumerable<DraftOperation> operations)
    {
        var staged = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in operations.Where(operation => operation.Kind == GdrSectionOperationKinds.Create))
        {
            if (operation.EntityId is not { } entity || !CanonicalId.TryParse(entity, out var entityId)) continue;
            staged[entity] = entityId.ToGuid();
            if (operation.After.TryGetValue("id", out var number) && number.ValueKind == System.Text.Json.JsonValueKind.String)
                staged[number.GetString()!] = entityId.ToGuid();
        }
        return staged;
    }

    /// <summary>
    /// Apply is refused a Proposal citing a Guide section that is neither in the project nor created by the Proposal itself,
    /// such as one deleted, or staged in a Draft since discarded.
    /// </summary>
    internal static Refusal? ApplyMissingGuideRefusal(ProjectLocator project, string proposalId,
        IReadOnlyList<OperationEnvelope> operations, bool pendingChanges = false)
    {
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
        var id = NormalizeId(proposalId);
        return new Refusal(RefusalCodes.ApplyGuideSectionMissing, FailureReason.Refused,
            $"Proposal {id} cites Grammar Guide section(s) that no longer exist ({string.Join(", ", missing)}), so nothing was applied. " +
            "Restage the changes citing a section that exists (`guide list --project <fwdata>` lists them), or restore the section first.",
            Fact(("proposalId", id), ("sections", string.Join(",", missing))));
    }

    /// <summary>
    /// An agent's Apply is refused a Proposal that holds a grammar change an agent staged citing no Guide section, however
    /// the change got there; nothing is applied.
    /// </summary>
    internal static Refusal? AgentApplyUncitedRefusal(string proposalId, IEnumerable<OperationEnvelope> operations,
        bool pendingChanges = false)
    {
        if (!IsAgentCall) return null;
        var uncited = operations.Where(operation =>
            OperationGuideRefs.FromProvenance(operation.Provenance) is { By: OperationGuideRefs.Agent, Sections.Count: 0 }).ToArray();
        if (uncited.Length == 0) return null;
        var id = NormalizeId(proposalId);
        return new Refusal(RefusalCodes.ApplyAgentChangesUncited, FailureReason.Refused,
            $"Proposal {id} holds {uncited.Length} grammar change(s) an agent staged without citing a Grammar Guide section " +
            $"({string.Join(", ", uncited.Select(operation => operation.OperationId.Value).Take(5))}). " +
            "An agent does not apply them. Restage them with --guide <section-id>, or ask the person to run: " +
            (pendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            Fact(("proposalId", id), ("operationIds", string.Join(",", uncited.Select(operation => operation.OperationId.Value)))));
    }

    /// <summary>
    /// An agent's Apply is refused a Proposal that retires a pattern a person has approved, however long ago the retirement was
    /// staged; the approval may have come after it. A person applies it.
    /// </summary>
    internal static Refusal? AgentApplyRetireApprovedRefusal(ProjectLocator project, string proposalId,
        IEnumerable<OperationEnvelope> operations, bool pendingChanges = false)
    {
        if (!IsAgentCall) return null;
        var retired = operations.Where(operation => operation.Kind == GuidePatternOperationKinds.Retire && operation.Target is not null)
            .Select(operation => operation.Target!.Value.ToGuid()).Distinct().ToArray();
        if (retired.Length == 0) return null;
        var approved = ProjectReadCache.ReadSaved(project, (_, cache) =>
            GdrPatternReader.Scan(cache).Where(pattern => retired.Contains(pattern.Id) && pattern.Block?.Approval is not null)
                .Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).ToArray());
        if (approved.Length == 0) return null;
        var id = NormalizeId(proposalId);
        return new Refusal(RefusalCodes.GuidePatternApprovedPersonOnly, FailureReason.Refused,
            $"Proposal {id} retires pattern(s) a person approved ({string.Join(", ", approved)}), so only a person applies it. " +
            "Ask the person to run: " +
            (pendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            Fact(("proposalId", id), ("patterns", string.Join(",", approved))));
    }
}
