using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Tracks added or edited allomorphs from a Proposal and records which ones were never selected on any parsed word
/// during the Trial's single reporting pass. Never triggers extra parser runs or gates Trial/Apply.
/// </summary>
internal sealed class NeverFiredAllomorphTracker
{
    private readonly HashSet<Guid> _directAllomorphs;
    private readonly HashSet<Guid> _editedEnvironments;
    private readonly HashSet<Guid> _deletedAllomorphs;
    private readonly HashSet<Guid> _deletedLexemeEntries;
    private readonly HashSet<Guid> _seen = [];
    private int _parsedWords;
    private bool _incomplete;

    private NeverFiredAllomorphTracker(
        HashSet<Guid> directAllomorphs,
        HashSet<Guid> editedEnvironments,
        HashSet<Guid> deletedAllomorphs,
        HashSet<Guid> deletedLexemeEntries)
    {
        _directAllomorphs = directAllomorphs;
        _editedEnvironments = editedEnvironments;
        _deletedAllomorphs = deletedAllomorphs;
        _deletedLexemeEntries = deletedLexemeEntries;
    }

    /// <summary>
    /// Creates a tracker for <paramref name="operations"/>, or returns <see langword="null"/> when the Proposal
    /// adds or edits no allomorphs or phonological environments.
    /// </summary>
    internal static NeverFiredAllomorphTracker? ForProposal(IReadOnlyList<OperationEnvelope> operations)
    {
        var direct = new HashSet<Guid>();
        var envs = new HashSet<Guid>();
        var deleted = new HashSet<Guid>();
        var deletedLexemeEntries = new HashSet<Guid>();

        foreach (var operation in operations)
        {
            switch (operation.Kind)
            {
                case LexEntryLexemeFormOperationKinds.CreateLexemeForm:
                    if (operation.Target is { } lexOwner)
                        deletedLexemeEntries.Remove(lexOwner.ToGuid());
                    if (operation.EntityId is { } createdLexeme)
                        direct.Add(createdLexeme.ToGuid());
                    break;

                case LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms:
                    if (operation.EntityId is { } created)
                        direct.Add(created.ToGuid());
                    break;

                case MoFormFormOperationKinds.SetForm:
                case MoFormFormOperationKinds.ClearForm:
                case MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv:
                case MoAffixAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv:
                case MoAffixAllomorphPositionOperationKinds.AddRefPosition:
                case MoAffixAllomorphPositionOperationKinds.RemoveRefPosition:
                case MoAffixAllomorphPositionOperationKinds.MovePosition:
                case MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv:
                case MoStemAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv:
                case MoStemAllomorphStemNameOperationKinds.SetStemName:
                case MoStemAllomorphStemNameOperationKinds.ClearStemName:
                    if (operation.Target is { } target)
                        direct.Add(target.ToGuid());
                    break;

                case PhEnvironmentStringRepresentationOperationKinds.Set:
                case PhEnvironmentStringRepresentationOperationKinds.Clear:
                    if (operation.Target is { } envTarget)
                        envs.Add(envTarget.ToGuid());
                    break;

                case LexEntryLexemeFormOperationKinds.DeleteLexemeForm:
                    if (operation.Target is { } deletedLexOwner)
                        deletedLexemeEntries.Add(deletedLexOwner.ToGuid());
                    break;

                case AlternateFormRetirementOperationKinds.DeleteAlternateForm:
                    if (operation.After is { ValueKind: System.Text.Json.JsonValueKind.Object } deleteAfter &&
                        deleteAfter.TryGetProperty("forms", out var deletedForms) &&
                        deletedForms.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var item in deletedForms.EnumerateArray())
                        {
                            if (TryToGuid(item.GetString(), out var deletedFormGuid))
                                deleted.Add(deletedFormGuid);
                        }
                    }
                    break;

                case AffixProcessDeleteOperationKinds.Delete:
                    if (operation.Target is { } deletedProcess)
                        deleted.Add(deletedProcess.ToGuid());
                    break;

                case AlternateFormRemoveOperationKinds.Remove:
                    if (operation.After is { ValueKind: System.Text.Json.JsonValueKind.Object } removeAfter &&
                        removeAfter.TryGetProperty("form", out var removedForm) &&
                        TryToGuid(removedForm.GetString(), out var removedFormGuid))
                        deleted.Add(removedFormGuid);
                    break;
            }
        }

        direct.ExceptWith(deleted);
        if (direct.Count == 0 && envs.Count == 0)
            return null;
        return new NeverFiredAllomorphTracker(direct, envs, deleted, deletedLexemeEntries);
    }

    /// <summary>Records every allomorph selected by <paramref name="after"/> on a completed after-side word.</summary>
    internal void Observe(Completion completion, bool unsegmented, ParseWordEvidence? after)
    {
        if (unsegmented) return;
        if (completion != Completion.Complete)
        {
            _incomplete = true;
            return;
        }
        if (after is not { InvalidShape: false, Refusal: null, Analyses: { Count: > 0 } analyses })
            return;

        _parsedWords++;
        foreach (var analysis in analyses)
        {
            if (analysis.Signature is { Morphemes.Length: > 0 } signature)
            {
                foreach (var morpheme in signature.Morphemes)
                {
                    if (TryToGuid(morpheme.AllomorphId, out var guid))
                        _seen.Add(guid);
                    else
                        _incomplete = true;
                }
            }
            else if (analysis.Morphs.Count > 0)
            {
                foreach (var morph in analysis.Morphs)
                {
                    if (TryToGuid(morph.Form, out var guid))
                        _seen.Add(guid);
                    else
                        _incomplete = true;
                }
            }
            else
            {
                _incomplete = true;
            }
        }
    }

    /// <summary>
    /// Builds the summary using <paramref name="cache"/> (when available) to resolve edited environments and
    /// display names, skipping deleted forms (when <paramref name="isCandidateCache"/> is true or tracked as
    /// deleted in the Proposal) and entries marked do-not-use-for-parsing.
    /// </summary>
    internal NeverFiredAllomorphsSummary? Build(LcmCache? cache, bool isCandidateCache = true)
    {
        var tracked = new HashSet<Guid>(_directAllomorphs);
        if (cache is not null && _editedEnvironments.Count > 0)
        {
            foreach (var form in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances())
            {
                if (_deletedAllomorphs.Contains(form.Guid)) continue;
                if (!isCandidateCache && IsDeletedLexemeForm(form)) continue;
                if (EnvironmentsOf(form).Any(env => _editedEnvironments.Contains(env.Guid)))
                    tracked.Add(form.Guid);
            }
        }

        var items = new List<NeverFiredAllomorph>();
        var trackedCount = 0;
        var neverFiredCount = 0;
        var objects = cache?.ServiceLocator.ObjectRepository;

        foreach (var guid in tracked)
        {
            if (_deletedAllomorphs.Contains(guid)) continue;
            IMoForm? resolved = null;
            if (objects is not null)
            {
                if (objects.TryGetObject(guid, out var found))
                {
                    if (found is not IMoForm form) continue;
                    if (form.Owner is ILexEntry { DoNotUseForParsing: true }) continue;
                    if (!isCandidateCache && IsDeletedLexemeForm(form)) continue;
                    resolved = form;
                }
                else if (isCandidateCache)
                {
                    continue;
                }
            }

            trackedCount++;
            if (_seen.Contains(guid)) continue;
            neverFiredCount++;

            string? formText = null;
            string? headword = null;
            string[] environments = [];
            if (resolved is not null)
            {
                formText = DisplayText(resolved.Form);
                var rawHeadword = (resolved.Owner as ILexEntry)?.HeadWord?.Text;
                headword = string.IsNullOrWhiteSpace(rawHeadword) || rawHeadword == "***" ? null : rawHeadword;
                environments = EnvironmentsOf(resolved)
                    .Select(env => env.StringRepresentation?.Text)
                    .Where(text => !string.IsNullOrWhiteSpace(text))
                    .Select(text => text!.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
            }

            items.Add(new NeverFiredAllomorph(CanonicalId.FromGuid(guid).Value, formText, headword, environments));
        }

        if (trackedCount == 0)
            return null;

        var ordered = items
            .OrderBy(item => item.EntryHeadword ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(item => item.Form ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(item => item.AllomorphId, StringComparer.Ordinal)
            .Take(NeverFiredAllomorphsSummary.MaxListed)
            .ToArray();

        return new NeverFiredAllomorphsSummary(trackedCount, neverFiredCount, _parsedWords, ordered)
        {
            Incomplete = _incomplete,
        };
    }

    private bool IsDeletedLexemeForm(IMoForm form) =>
        form.Owner is ILexEntry owner &&
        owner.LexemeFormOA?.Guid == form.Guid &&
        _deletedLexemeEntries.Contains(owner.Guid);

    private static string? DisplayText(IMultiUnicode? text)
    {
        if (text is null) return null;
        var value = text.VernacularDefaultWritingSystem?.Text;
        if (string.IsNullOrWhiteSpace(value))
            value = text.BestVernacularAlternative?.Text;
        return string.IsNullOrWhiteSpace(value) || value == "***" ? null : value;
    }

    private static IEnumerable<IPhEnvironment> EnvironmentsOf(IMoForm form) => form switch
    {
        IMoStemAllomorph stem => stem.PhoneEnvRC,
        IMoAffixAllomorph affix => affix.PhoneEnvRC.Concat(affix.PositionRS),
        _ => [],
    };

    private static bool TryToGuid(string? id, out Guid guid)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            guid = Guid.Empty;
            return false;
        }
        if (CanonicalId.TryParse(id, out var canonical))
        {
            guid = canonical.ToGuid();
            return guid != Guid.Empty;
        }
        return Guid.TryParse(id, out guid) && guid != Guid.Empty;
    }
}
