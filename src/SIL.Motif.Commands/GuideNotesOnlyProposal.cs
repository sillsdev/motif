using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Recognizes a Proposal that only edits Grammar Guide sections, adds Guide sources or edits the Notes of Text
/// segments. None reaches the
/// grammar, the lexicon or a parse, so no word can be lost and the Autonomous green gate has nothing to measure.
/// </summary>
internal static class GuideNotesOnlyProposal
{
    public const string ExemptionReason =
        "Every operation edits the Grammar Guide or the Note of a Text segment, so no word can be lost.";

    /// <summary>The reason the gate is exempt, or null when any operation is something else or no operation is given.</summary>
    public static string? ExemptionFor(IReadOnlyList<OperationEnvelope> operations, ISet<string> guideSectionGuids)
    {
        if (operations.Count == 0) return null;
        return operations.All(operation => IsNote(operation) || IsGuideEdit(operation, guideSectionGuids)) ? ExemptionReason : null;
    }

    /// <summary>True when <see cref="ExemptionFor"/> could accept this operation given the project's Guide sections.</summary>
    internal static bool MayBeExempt(OperationEnvelope operation) =>
        IsNote(operation) ||
        operation.Kind is GdrSectionOperationKinds.Create or StyleCreateOperationKinds.Create or GdrSectionOperationKinds.Move
            or GuideSourceOperationKinds.Create ||
        (operation.Kind is CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName or
            TextRichStringOperationKinds.Set or TextParagraphsOperationKinds.Set &&
         operation.Target is not null);

    private static bool IsNote(OperationEnvelope operation) => operation.Kind == EditTextNotesOperationKinds.Set;

    private static bool IsGuideEdit(OperationEnvelope operation, ISet<string> guideSectionGuids) =>
        operation.Kind is GdrSectionOperationKinds.Create or StyleCreateOperationKinds.Create or GdrSectionOperationKinds.Move
            or GuideSourceOperationKinds.Create ||
        // These kinds also edit other objects, so they count only on a section.
        (operation.Kind is CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName or
            TextRichStringOperationKinds.Set or TextParagraphsOperationKinds.Set &&
        operation.Target is { } target && guideSectionGuids.Contains(OperationSlotRegistry.ByGuid(target).Value));
}
