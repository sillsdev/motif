using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Answers;

/// <summary>One reading change of a Trial, with the id an Answer names it by.</summary>
/// <param name="Word">The measured spelling.</param>
/// <param name="Id">The change's id.</param>
/// <param name="Group">The change's signature group.</param>
/// <param name="Side">One of <see cref="ReadingChangeIds"/>'s sides.</param>
/// <param name="Signature">The changed Reading; for a sense change, the Reading before the change.</param>
internal sealed record TrialChange(string Word, string Id, string Group, string Side, ReadingSignature Signature)
{
    /// <summary>Every change of the forms, in word order.</summary>
    internal static IReadOnlyList<TrialChange> Of(IEnumerable<ReadingDeltaForm> forms)
    {
        var changes = new List<TrialChange>();
        foreach (var form in forms)
        {
            foreach (var (signature, _) in form.Retired)
                changes.Add(new(form.Word, ReadingChangeIds.Of(form.Word, ReadingChangeIds.Retired, signature),
                    ReadingChangeIds.GroupOf(ReadingChangeIds.Retired, signature), ReadingChangeIds.Retired, signature));
            foreach (var (signature, _) in form.Added)
                changes.Add(new(form.Word, ReadingChangeIds.Of(form.Word, ReadingChangeIds.Added, signature),
                    ReadingChangeIds.GroupOf(ReadingChangeIds.Added, signature), ReadingChangeIds.Added, signature));
            foreach (var (before, after, _) in form.SenseChanges ?? [])
                changes.Add(new(form.Word, ReadingChangeIds.OfSense(form.Word, before, after),
                    ReadingChangeIds.GroupOfSense(before, after), ReadingChangeIds.Sense, before));
        }
        return changes;
    }
}
