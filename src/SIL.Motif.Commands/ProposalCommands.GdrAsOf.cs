using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>
    /// The operations of the Draft named <paramref name="draftOrProposal"/>, or, when no Draft has that name, of the
    /// finalized Proposal with that id, for a read that shows what they would change.
    /// </summary>
    internal static CommandOutcome<IReadOnlyList<OperationEnvelope>> OperationsOf(MotifDatabase database, string draftOrProposal)
    {
        var repository = new ProposalRepository(database);
        try
        {
            if (repository.DraftNameExists(draftOrProposal))
            {
                if (!TryLoadDraft(repository, draftOrProposal, out var draft, out string _))
                    return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Refused(DraftNotFound(draftOrProposal));
                return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Success(
                    ProposalJsonParser.Parse(BuildProposalJson(draft)).Operations);
            }
            if (CanonicalId.TryParse(draftOrProposal, out var id))
                return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Success(repository.GetFinalized(id).Envelope.Operations);
        }
        catch (KeyNotFoundException)
        {
        }
        return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Refused(new Refusal("draft.not-found", FailureReason.NotFound,
            $"No Draft or Proposal is named '{draftOrProposal}'. Run 'motif proposals --include-set-aside' to see Proposals.", Fact(("draftName", draftOrProposal))));
    }

    /// <summary>
    /// The operation that adds the Guide section named <paramref name="id"/> by its section number or canonical id, or
    /// null when <paramref name="operations"/> add no such section.
    /// </summary>
    internal static OperationEnvelope? FindStagedGdrSection(IReadOnlyList<OperationEnvelope> operations, string id)
    {
        var wanted = id.Trim().Normalize(System.Text.NormalizationForm.FormD);
        var canonical = CanonicalId.TryParse(wanted, out var parsed) ? parsed : (CanonicalId?)null;
        return operations.LastOrDefault(operation => operation.Kind == GdrSectionOperationKinds.Create &&
            operation.EntityId is { } entity &&
            (canonical is { } given ? entity.ToGuid() == given.ToGuid() :
                operation.After is { } after && after.TryGetProperty("id", out var number) &&
                string.Equals(number.GetString()?.Normalize(System.Text.NormalizationForm.FormD), wanted, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The section <paramref name="create"/> adds, read from a scratch project with every operation of the Draft applied except
    /// the section's own title, abstract and Discussion edits: the section as its add alone makes it, which is what those edits
    /// replace. Null when the scratch project does not hold it.
    /// </summary>
    internal static GdrShowResponse? ReadStagedGdrSection(ProjectLocator project, IReadOnlyList<OperationEnvelope> operations,
        OperationEnvelope create, string projectName)
    {
        var entity = create.EntityId!.Value;
        var kept = operations.Where(operation => !EditsSectionField(operation, entity)).ToArray();
        var toPrepare = SelectForPreparation(kept, operation => AffectsGdrPreparation(operation, NoSectionTargets));
        return ProjectReadCache.ReadSaved(project, (_, cache) =>
        {
            var handler = cache.ServiceLocator.GetInstance<IActionHandler>();
            using var unit = new NonUndoableUnitOfWorkHelper(handler);
            unit.RollBack = false;
            using var writes = DeferredWrites.Begin(cache);
            OnPreparedOperations.Value?.Invoke(toPrepare.Count);
            ApplyToScratch(cache, toPrepare);
            var shown = GdrReader.Show(cache, entity.Value, projectName);
            writes.Complete();
            return shown;
        });
    }

    private static readonly IReadOnlySet<Guid> NoSectionTargets = new HashSet<Guid>();

    /// <summary>
    /// Whether <paramref name="operation"/> can affect reading or validating Guide section(s) in
    /// <paramref name="targetSectionIds"/> during scratch replay: Guide section creates/moves, style creates,
    /// writing-system operations, and field edits targeting those sections. Unrelated Draft operations are
    /// skipped during replay while still participating in slot, dependency, replacement, and revision checks.
    /// </summary>
    internal static bool AffectsGdrPreparation(OperationEnvelope operation, IReadOnlySet<Guid> targetSectionIds) =>
        operation.Kind is GdrSectionOperationKinds.Create or GdrSectionOperationKinds.Move
            or StyleCreateOperationKinds.Create
        || operation.Kind.StartsWith("writingSystems/", StringComparison.Ordinal)
        || (operation.Kind is CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName
                or CmPossibilityAbbreviationOperationKinds.SetAbbreviation or CmPossibilityAbbreviationOperationKinds.ClearAbbreviation
                or TextRichStringOperationKinds.Set or TextParagraphsOperationKinds.Set
            && operation.Target is { } target && targetSectionIds.Contains(target.ToGuid()));

    private static bool EditsSectionField(OperationEnvelope operation, CanonicalId section) =>
        operation.Target is { } target && target.ToGuid() == section.ToGuid() &&
        operation.Kind is TextParagraphsOperationKinds.Set or TextRichStringOperationKinds.Set
            or CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName;
}
