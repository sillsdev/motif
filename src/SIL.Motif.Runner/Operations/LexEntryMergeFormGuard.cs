using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>One pair of forms with equal text that an entry merge keeps apart, and the fields that differ.</summary>
/// <param name="Text">The text both forms share.</param>
/// <param name="Forms">The ids of the two forms.</param>
/// <param name="Differ">The names of the fields on which the two forms differ.</param>
internal sealed record KeptApartForms(string Text, IReadOnlyList<string> Forms, IReadOnlyList<string> Differ);

/// <summary>
/// Decides which forms LibLCM's entry merge may collapse. LibLCM merges alternate forms of one class, text and
/// morph type whatever else they say; Motif lets that happen only to true duplicates, so a form restricted to one
/// inflection class or environment keeps its own restriction beside an equal-text form of another.
/// </summary>
internal sealed class LexEntryMergeFormGuard
{
    private const string Separator = "";
    // Where a form sits in its owner says nothing about what the form is.
    private static readonly HashSet<string> PlacementFields = ["Guid", "Class", "Owner", "OwnFlid", "OwnOrd"];
    private readonly List<KeptApartForms> _keptApart = [];
    private readonly List<List<IMoForm>> _distinctGroups = [];
    private readonly ILexEntry _merged;

    /// <summary>Whether the merged entry's lexeme form must become an alternate form first, to stay apart.</summary>
    internal bool MovesMergedLexemeForm { get; private set; }

    /// <summary>Every pair kept apart, in a stable order.</summary>
    internal IReadOnlyList<KeptApartForms> KeptApart => _keptApart;

    internal LexEntryMergeFormGuard(ILexEntry merged, ILexEntry survivor)
    {
        _merged = merged;
        if (merged.LexemeFormOA is { } mergedLexeme && survivor.LexemeFormOA is { } survivorLexeme
            && mergedLexeme.ClassID == survivorLexeme.ClassID
            && Text(mergedLexeme) is { } text && Text(survivorLexeme) == text
            && Differences(mergedLexeme, survivorLexeme) is { Count: > 0 } differ)
        {
            Record(text, survivorLexeme, mergedLexeme, differ);
            MovesMergedLexemeForm = true;
        }

        var candidates = survivor.AlternateFormsOS.Concat(merged.AlternateFormsOS).ToList();
        if (MovesMergedLexemeForm || LibLcmMovesMergedLexemeFormToAlternates(merged, survivor))
            candidates.Add(merged.LexemeFormOA);
        foreach (var group in candidates.Where(form => Text(form) is not null)
                     .GroupBy(form => (form.GetType(), Text(form), form.MorphTypeRA?.Guid)))
        {
            var classes = new List<List<IMoForm>>();
            foreach (var form in group)
            {
                var home = classes.FirstOrDefault(cls => Differences(cls[0], form).Count == 0);
                if (home is null) classes.Add([form]);
                else home.Add(form);
            }
            if (classes.Count < 2) continue;
            for (var i = 0; i < classes.Count; i++)
            for (var j = i + 1; j < classes.Count; j++)
                Record(group.Key.Item2!, classes[i][0], classes[j][0], Differences(classes[i][0], classes[j][0]));
            _distinctGroups.AddRange(classes.Skip(1));
        }
    }

    /// <summary>Runs <paramref name="merge"/> with the distinct forms shielded from LibLCM's equal-text collapse.</summary>
    internal void Shielded(Action merge)
    {
        if (MovesMergedLexemeForm)
            _merged.AlternateFormsOS.Add(_merged.LexemeFormOA);
        var shielded = new List<(IMoForm Form, ITsString Original, int Ws)>();
        var number = 0;
        foreach (var group in _distinctGroups)
        {
            number++;
            foreach (var form in group)
            {
                var ws = form.Cache.DefaultVernWs;
                var original = form.Form.get_String(ws);
                shielded.Add((form, original, ws));
                form.Form.set_String(ws, Text(form) + Separator + number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        try
        {
            merge();
        }
        finally
        {
            foreach (var (form, original, ws) in shielded)
                if (form.IsValidObject)
                    form.Form.set_String(ws, original);
        }
    }

    private static bool LibLcmMovesMergedLexemeFormToAlternates(ILexEntry merged, ILexEntry survivor) =>
        merged.LexemeFormOA is { } mergedLexeme && survivor.LexemeFormOA is { } survivorLexeme
        && Text(mergedLexeme) is { } mergedText && Text(survivorLexeme) is { } survivorText && mergedText != survivorText;

    private void Record(string text, IMoForm first, IMoForm second, IReadOnlyList<string> differ) =>
        _keptApart.Add(new KeptApartForms(text,
            [CanonicalId.FromGuid(first.Guid).Value, CanonicalId.FromGuid(second.Guid).Value], differ));

    // Empty text is a text too: LibLCM collapses empty-text forms of one type and morph type like any other.
    private static string? Text(IMoForm form) => form.Form.VernacularDefaultWritingSystem?.Text;

    /// <summary>The names of the fields on which two forms differ; empty when they are true duplicates.</summary>
    internal static List<string> Differences(IMoForm first, IMoForm second)
    {
        var cache = first.Cache;
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var data = cache.DomainDataByFlid;
        var differ = new List<string>();
        foreach (var flid in metadata.GetFields(first.ClassID, true, (int)CellarPropertyTypeFilter.All))
        {
            if (((IFwMetaDataCache)metadata).get_IsVirtual(flid)) continue;
            var name = metadata.GetFieldName(flid);
            if (PlacementFields.Contains(name)) continue;
            var type = (CellarPropertyType)metadata.GetFieldType(flid);
            var unequal = type switch
            {
                CellarPropertyType.Boolean => data.get_BooleanProp(first.Hvo, flid) != data.get_BooleanProp(second.Hvo, flid),
                CellarPropertyType.Integer => data.get_IntProp(first.Hvo, flid) != data.get_IntProp(second.Hvo, flid),
                CellarPropertyType.Unicode => data.get_UnicodeProp(first.Hvo, flid) != data.get_UnicodeProp(second.Hvo, flid),
                CellarPropertyType.String => data.get_StringProp(first.Hvo, flid)?.Text != data.get_StringProp(second.Hvo, flid)?.Text,
                CellarPropertyType.MultiString or CellarPropertyType.MultiUnicode =>
                    Alternatives(data, first.Hvo, flid) != Alternatives(data, second.Hvo, flid),
                CellarPropertyType.ReferenceAtom => data.get_ObjectProp(first.Hvo, flid) != data.get_ObjectProp(second.Hvo, flid),
                CellarPropertyType.ReferenceCollection => !Items(data, first.Hvo, flid).Order().SequenceEqual(Items(data, second.Hvo, flid).Order()),
                CellarPropertyType.ReferenceSequence => !Items(data, first.Hvo, flid).SequenceEqual(Items(data, second.Hvo, flid)),
                // Owned content, such as an affix process's rule parts, keeps the forms apart unseen.
                CellarPropertyType.OwningAtom => data.get_ObjectProp(first.Hvo, flid) != 0 || data.get_ObjectProp(second.Hvo, flid) != 0,
                CellarPropertyType.OwningCollection or CellarPropertyType.OwningSequence =>
                    data.get_VecSize(first.Hvo, flid) != 0 || data.get_VecSize(second.Hvo, flid) != 0,
                _ => false,
            };
            if (unequal) differ.Add(name);
        }
        return differ;
    }

    private static IEnumerable<int> Items(ISilDataAccess data, int hvo, int flid)
    {
        var size = data.get_VecSize(hvo, flid);
        for (var index = 0; index < size; index++) yield return data.get_VecItem(hvo, flid, index);
    }

    private static string Alternatives(ISilDataAccess data, int hvo, int flid)
    {
        var values = data.get_MultiStringProp(hvo, flid);
        var text = new StringBuilder();
        for (var index = 0; index < values.StringCount; index++)
        {
            var value = values.GetStringFromIndex(index, out var ws);
            if (value is { Length: > 0 }) text.Append(ws).Append('=').Append(value.Text).Append('\n');
        }
        return text.ToString();
    }
}
