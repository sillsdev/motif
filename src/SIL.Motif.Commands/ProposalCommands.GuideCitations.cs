using SIL.LCModel;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.Commands;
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
        ["compose", "compose-batch", "add-set-gloss", "add-delete-lexeme-form", "promote-gloss", "import"];

    /// <summary>Whether the command named <paramref name="name"/> stages a grammar change that can cite Guide sections.</summary>
    public static bool CitesGuideSections(string name) =>
        DraftComposers.ContainsKey(name) || GuideCitingVerbs.Contains(name, StringComparer.Ordinal);

    /// <summary>
    /// What an intent cites: the sections it names, else the call's default. A person's change needs none; an agent's must
    /// resolve at least one. A named section that does not resolve is refused for either caller.
    /// </summary>
    /// <returns>
    /// The references to record on each operation, or <see langword="null"/> when a person cited nothing and none is recorded.
    /// </returns>
    /// <exception cref="AnswerRefusal">An agent cited nothing, or a named section does not resolve.</exception>
    internal static OperationGuideRefs? ResolveGuideCitation(LcmCache cache, IReadOnlyList<string>? perIntent, bool agent)
    {
        var named = perIntent ?? GuideCitation.Default;
        var who = agent ? OperationGuideRefs.Agent : OperationGuideRefs.Person;
        if (named is not { Count: > 0 })
        {
            if (!agent) return null;
            throw new AnswerRefusal(RefusalCodes.GuideCiteRequired, FailureReason.InvalidArgument,
                "An agent's grammar change must cite at least one Grammar Guide section, and this one cites none. " +
                "Repeat the call with --guide <GDR-n>[,<GDR-n>...] (MCP: the guide argument, or guides on a compose or compose_batch " +
                "row). List the sections with `guide list --project <fwdata>` (MCP: motif_guide_show without id).");
        }
        var sections = new List<Guid>();
        foreach (var id in named)
        {
            var section = GdrEvidenceReader.FindSection(cache, id) ??
                throw new AnswerRefusal(RefusalCodes.GuideCiteRequired, FailureReason.InvalidArgument,
                    $"No Grammar Guide section is named '{id}', so the change cites no section that resolves. " +
                    "Cite a section that exists: list them with `guide list --project <fwdata>` (MCP: motif_guide_show without id), " +
                    "then repeat the call with --guide <GDR-n>[,<GDR-n>...].");
            if (!sections.Contains(section.Guid)) sections.Add(section.Guid);
        }
        return new OperationGuideRefs(who, sections);
    }

    /// <summary>Resolves the call's citation for a verb that stages without composing, opening the project only when it must.</summary>
    internal static OperationGuideRefs? ResolveGuideCitationFor(MotifDatabase database, ProjectLocator project)
    {
        var agent = IsAgentCall;
        if (!agent && GuideCitation.Default is not { Count: > 0 }) return null;
        using var scope = ComposeProjectScope.Ensure(database, project);
        return ProjectReadCache.ReadSaved(project, (_, cache) => ResolveGuideCitation(cache, null, agent));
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
            "An agent does not apply them. Restage them with --guide <GDR-n>, or ask the person to run: " +
            (pendingChanges ? "motif apply --all-pending --project <fwdata>." : $"motif apply --proposal {id} --project <fwdata>."),
            Fact(("proposalId", id), ("operationIds", string.Join(",", uncited.Select(operation => operation.OperationId.Value)))));
    }
}
