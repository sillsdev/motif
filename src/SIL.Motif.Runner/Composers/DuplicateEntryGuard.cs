using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>An entry a Draft not yet applied would create, reduced to what makes two entries the same.</summary>
/// <param name="Entry">The entry's id.</param>
/// <param name="Form">The lexeme form.</param>
/// <param name="MorphType">The morph type id.</param>
/// <param name="Category">The grammatical info's category id.</param>
/// <param name="ToCategory">The category a derivational affix makes, else null.</param>
/// <param name="Gloss">The sense's gloss.</param>
/// <param name="Origin">Where the entry comes from, such as "Draft 'a'".</param>
public sealed record PendingEntry(Guid Entry, string Form, Guid MorphType, Guid Category, Guid? ToCategory, string Gloss, string Origin);

/// <summary>A refusal to author an entry that duplicates an existing one.</summary>
public sealed class DuplicateEntryRefusal(string message, IReadOnlyDictionary<string, string> facts)
    : ProposalRefusalException(RefusalCodes.AuthorLexicalEntryDuplicate, FailureReason.Refused, message, facts);

/// <summary>Stops a new entry that repeats an existing one, since the parser would read each of its words twice.</summary>
public static class DuplicateEntryGuard
{
    private static readonly AsyncLocal<Scope?> Current = new();

    private sealed record Scope(Func<IReadOnlyList<PendingEntry>> Pending, Func<Guid, string?> OriginOf);

    /// <summary>Makes <paramref name="pending"/> and the origin names visible to every entry authored until disposed.</summary>
    /// <param name="pending">Entries other Drafts would create, read only when an entry is authored.</param>
    /// <param name="originOf">Names the Draft an entry in the scratch project came from, or null when it is the project's own.</param>
    public static IDisposable Begin(Func<IReadOnlyList<PendingEntry>> pending, Func<Guid, string?> originOf)
    {
        var previous = Current.Value;
        Current.Value = new Scope(pending, originOf);
        return new Restore(previous);
    }

    /// <summary>Checks entries authored until disposed against the project's own entries only.</summary>
    public static IDisposable BeginProjectOnly() => Begin(() => [], _ => null);

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    /// <summary>The entries a Draft's operations create, with the facts the duplicate test reads.</summary>
    public static IReadOnlyList<PendingEntry> PendingFrom(IReadOnlyList<OperationEnvelope> operations, string origin)
    {
        var senseOwner = new Dictionary<string, string>(StringComparer.Ordinal);
        var senseMsa = new Dictionary<string, string>(StringComparer.Ordinal);
        var glosses = new Dictionary<string, string>(StringComparer.Ordinal);
        var forms = new Dictionary<string, (string Text, string MorphType)>(StringComparer.Ordinal);
        var categories = new Dictionary<string, (string From, string? To)>(StringComparer.Ordinal);
        var entries = new List<string>();
        foreach (var operation in operations)
        {
            var target = operation.Target?.Value;
            var after = operation.After;
            if (operation.Kind == LexDbEntriesOperationKinds.Create && operation.EntityId is { } entry) entries.Add(entry.Value);
            else if (operation.Kind == LexEntrySensesOperationKinds.Create && operation.EntityId is { } sense && target is not null)
                senseOwner[sense.Value] = target;
            else if (operation.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm && target is not null && after is { } payload &&
                     payload.TryGetProperty("text", out var text) && payload.TryGetProperty("morphType", out var morph))
                forms[target] = (text.GetString() ?? "", morph.GetString() ?? "");
            else if (operation.Kind == LexicalSenseOperationKinds.SetGloss && target is not null && after is { } glossPayload &&
                     glossPayload.TryGetProperty("text", out var gloss))
                glosses[target] = gloss.GetString() ?? "";
            else if (operation.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis && target is not null &&
                     after is { } msaPayload && msaPayload.TryGetProperty("ref", out var msa))
                senseMsa[target] = msa.GetString() ?? "";
            else if (target is not null && after is { } refPayload && refPayload.TryGetProperty("ref", out var category) &&
                     category.GetString() is { } categoryId)
            {
                if (operation.Kind is MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech or MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech
                    or MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech or MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech)
                    categories[target] = (categoryId, categories.GetValueOrDefault(target).To);
                else if (operation.Kind == MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech)
                    categories[target] = (categories.GetValueOrDefault(target).From ?? "", categoryId);
            }
        }
        var found = new List<PendingEntry>();
        foreach (var (sense, owner) in senseOwner)
        {
            if (!entries.Contains(owner) || !forms.TryGetValue(owner, out var form) || !glosses.TryGetValue(sense, out var gloss) ||
                !senseMsa.TryGetValue(sense, out var msaId) || !categories.TryGetValue(msaId, out var pair) || pair.From.Length == 0)
                continue;
            if (!CanonicalId.TryParse(owner, out var entryId) || !CanonicalId.TryParse(form.MorphType, out var morphId) ||
                !CanonicalId.TryParse(pair.From, out var fromId)) continue;
            Guid? to = pair.To is not null && CanonicalId.TryParse(pair.To, out var toId) ? toId.ToGuid() : null;
            found.Add(new PendingEntry(entryId.ToGuid(), form.Text, morphId.ToGuid(), fromId.ToGuid(), to, gloss, origin));
        }
        return found;
    }

    /// <summary>Throws <see cref="DuplicateEntryRefusal"/> when <paramref name="intent"/> repeats an entry already there.</summary>
    internal static void Require(LcmCache cache, AuthorLexicalEntryIntent intent, Guid? creating)
    {
        var form = intent.Form.Normalize(NormalizationForm.FormC);
        var gloss = intent.Gloss.Normalize(NormalizationForm.FormC).Trim();
        var morph = intent.MorphType.ToGuid();
        var category = intent.Msa.Category.ToGuid();
        var to = intent.Msa.ToCategory?.ToGuid();
        var scope = Current.Value;
        // Only a caller that opened a scope has chosen to stop duplicates.
        if (scope is null) return;
        var ws = cache.WritingSystemFactory.GetWsFromStr(intent.FormWritingSystem);
        var analysisWs = cache.WritingSystemFactory.GetWsFromStr(intent.AnalysisWritingSystem);
        foreach (var entry in cache.LangProject.LexDbOA.Entries)
        {
            var existing = entry.LexemeFormOA;
            if (entry.Guid == creating) continue;
            if (existing is null || existing.MorphTypeRA?.Guid != morph ||
                existing.Form.get_String(ws).Text?.Normalize(NormalizationForm.FormC) != form) continue;
            foreach (var sense in entry.SensesOS)
            {
                if (sense.Gloss.get_String(analysisWs).Text?.Normalize(NormalizationForm.FormC).Trim() != gloss) continue;
                var (from, makes) = CategoriesOf(sense.MorphoSyntaxAnalysisRA);
                if (from != category || makes != to) continue;
                Refuse(form, gloss, entry.Guid, scope.OriginOf(entry.Guid) ?? "the project");
            }
        }
        foreach (var pending in scope.Pending())
            if (pending.Entry != creating && pending.Form.Normalize(NormalizationForm.FormC) == form && pending.Gloss.Normalize(NormalizationForm.FormC).Trim() == gloss &&
                pending.MorphType == morph && pending.Category == category && pending.ToCategory == to)
                Refuse(form, gloss, pending.Entry, pending.Origin);
    }

    private static (Guid? From, Guid? To) CategoriesOf(IMoMorphSynAnalysis? msa) => msa switch
    {
        IMoStemMsa stem => (stem.PartOfSpeechRA?.Guid, null),
        IMoInflAffMsa infl => (infl.PartOfSpeechRA?.Guid, null),
        IMoDerivAffMsa deriv => (deriv.FromPartOfSpeechRA?.Guid, deriv.ToPartOfSpeechRA?.Guid),
        IMoUnclassifiedAffixMsa other => (other.PartOfSpeechRA?.Guid, null),
        _ => (null, null),
    };

    private static void Refuse(string form, string gloss, Guid entry, string origin) =>
        throw new DuplicateEntryRefusal(
            $"'AuthorLexicalEntry': entry {CanonicalId.FromGuid(entry).Value} from {origin} already has the form '{form}', this category and the gloss '{gloss}'; " +
            "a second entry would make the parser read each of its words twice.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["existingEntry"] = CanonicalId.FromGuid(entry).Value,
                ["origin"] = origin,
                ["form"] = form,
                ["gloss"] = gloss,
            });
}
