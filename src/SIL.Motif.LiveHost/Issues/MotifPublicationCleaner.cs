using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>What the cleaning cut, and what it left for a person to read.</summary>
public sealed record MotifCleaning(IReadOnlyList<PublishCleaned> Cleaned, IReadOnlyList<MotifShippedName> Unsure);

/// <summary>Cuts from a private project copy what names a person or a machine and can be cut without loss.</summary>
public static class MotifPublicationCleaner
{
    private const int PlaceLimit = 10;

    // Each cleaner gives one place for every thing it cuts.
    private static readonly (string Kind, Func<LcmCache, List<MotifShippedName>, IEnumerable<string>> Clean)[] Cleaners =
    [
        ("source-path", SourcePaths),
        ("note-path", NotePaths),
        ("apply-record-unreadable", (cache, _) => UnreadableApplyRecords(cache)),
        ("apply-note", (cache, _) => ApplyNoteMessages(cache)),
        ("apply-message", (cache, _) => ApplyRecords(cache, description: true)),
        ("apply-user", (cache, _) => ApplyRecords(cache, description: false)),
    ];

    /// <summary>Cleans the copy and counts what was cut, by kind.</summary>
    public static MotifCleaning Clean(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var cleaned = new List<PublishCleaned>();
        // Read first: a record whose message is cut no longer shows that it had one.
        var unsure = ApplyNotes(cache).Where(note => note.Message is null)
            .Select(note => new MotifShippedName("apply-note-unsure", Place(note.Record))).ToList();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var (kind, clean) in Cleaners)
            {
                var places = clean(cache, unsure).ToList();
                if (places.Count > 0)
                    cleaned.Add(new PublishCleaned(kind, places.Count, places.Distinct().Take(PlaceLimit).ToList()));
            }
        });
        return new MotifCleaning(cleaned, unsure);
    }

    private static string Place(IRnGenericRec record) => $"field Description of RnGenericRec record {record.Guid}";

    // Message is null unless the record has the note's type and its receipt line, with the message right after it.
    private static IEnumerable<(IRnGenericRec Record, IStTxtPara? Message)> ApplyNotes(LcmCache cache)
    {
        foreach (var record in cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().AllInstances())
        {
            var paragraphs = record.DescriptionOA?.ParagraphsOS.OfType<IStTxtPara>().ToList();
            if (paragraphs is null || !paragraphs.Any(IsMessage)) continue;
            var receipt = paragraphs.FindLastIndex(paragraph => ApplyNoteWriter.IsReceipt(paragraph.Contents?.Text));
            var typed = record.TypeRA is { } type && type.Name.AvailableWritingSystemIds.Any(ws =>
                type.Name.get_String(ws).Text == ApplyNoteWriter.RecordTypeName);
            if (!typed && receipt < 0) continue;
            var next = typed && receipt >= 0 ? paragraphs.ElementAtOrDefault(receipt + 1) : null;
            yield return (record, next is not null && IsMessage(next) ? next : null);
        }
    }

    private static bool IsMessage(IStTxtPara paragraph) =>
        paragraph.Contents?.Text?.StartsWith(ApplyNoteWriter.MessagePrefix, StringComparison.Ordinal) == true;

    private static IEnumerable<string> ApplyNoteMessages(LcmCache cache)
    {
        foreach (var (record, message) in ApplyNotes(cache).ToList())
        {
            if (message is null) continue;
            record.DescriptionOA.ParagraphsOS.Remove(message);
            yield return Place(record);
        }
    }

    // Nothing reads such a record, and its fields cannot be told apart to cut one.
    private static IEnumerable<string> UnreadableApplyRecords(LcmCache cache)
    {
        var resources = cache.LangProject.LexDbOA.ResourcesOC;
        foreach (var resource in resources.ToList())
        {
            if (AppliedLogFormat.TryParse(resource.Name, resource.Version, out _, out var foreign, out _) || foreign)
                continue;
            var place = $"CmResource record {resource.Guid}";
            resources.Remove(resource);
            yield return place;
        }
    }

    private static IEnumerable<string> SourcePaths(LcmCache cache, List<MotifShippedName> unsure)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var data = cache.DomainDataByFlid;
        var fields = metadata.GetFieldIds().Where(flid =>
            metadata.GetFieldName(flid) == ScriptureSourceFields.PathField &&
            metadata.GetOwnClsName(flid) == ScriptureSourceFields.FieldOwnerClass).ToList();
        foreach (var flid in fields)
        {
            var type = (CellarPropertyType)metadata.GetFieldType(flid);
            foreach (var item in cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances())
            {
                var place = $"field {ScriptureSourceFields.PathField} of {item.ClassName} record {item.Guid}";
                if (type == CellarPropertyType.String)
                {
                    var (cut, count) = Cut(data.get_StringProp(item.Hvo, flid), wholeValue: true, place, unsure);
                    if (count == 0) continue;
                    data.SetString(item.Hvo, flid, cut);
                    for (var index = 0; index < count; index++) yield return place;
                }
                else if (type is CellarPropertyType.MultiString or CellarPropertyType.MultiUnicode)
                {
                    foreach (var (ws, value) in Alternatives(data.get_MultiStringProp(item.Hvo, flid)))
                    {
                        var (cut, count) = Cut(value, wholeValue: true, place, unsure);
                        if (count == 0) continue;
                        data.SetMultiStringAlt(item.Hvo, flid, ws, cut);
                        for (var index = 0; index < count; index++) yield return place;
                    }
                }
            }
        }
    }

    private static IEnumerable<string> NotePaths(LcmCache cache, List<MotifShippedName> unsure)
    {
        foreach (var note in cache.ServiceLocator.GetInstance<INoteRepository>().AllInstances())
            foreach (var (ws, value) in Alternatives(note.Content))
            {
                var place = $"field Content of Note record {note.Guid}";
                var (cut, count) = Cut(value, wholeValue: false, place, unsure);
                if (count == 0) continue;
                note.Content.set_String(ws, cut);
                for (var index = 0; index < count; index++) yield return place;
            }
    }

    // A record's digest covers neither its message nor its user.
    private static IEnumerable<string> ApplyRecords(LcmCache cache, bool description)
    {
        foreach (var resource in cache.LangProject.LexDbOA.ResourcesOC)
        {
            if (!description && IsMarker(resource)) continue;
            if (AppliedLogFormat.Emptied(resource.Name, description) is not { } emptied) continue;
            resource.Name = emptied;
            yield return $"field Name of CmResource record {resource.Guid}";
        }
    }

    // A user that says how the Apply was run, and names nobody, stays.
    private static bool IsMarker(ICmResource resource) =>
        AppliedLogFormat.TryParse(resource.Name, resource.Version, out var entry, out _, out _) &&
        (ApplyModes.IsKnown(entry!.User) || entry.User == "external-host");

    private static List<(int Ws, ITsString Value)> Alternatives(ITsMultiString multi) =>
        Enumerable.Range(0, multi.StringCount).Select(index =>
        {
            var value = multi.GetStringFromIndex(index, out var ws);
            return (ws, value);
        }).ToList();

    // Whether a slash still follows a kept name before the line, the quotes or the next cut path ends.
    private static bool LeavesASeparator(string cut, IReadOnlyList<(int Start, int Length)> folders)
    {
        var removed = 0;
        for (var index = 0; index < folders.Count; index++)
        {
            var from = folders[index].Start - removed;
            removed += folders[index].Length;
            var to = index + 1 < folders.Count ? folders[index + 1].Start - removed : cut.Length;
            var end = cut.AsSpan(from, to - from).IndexOfAny("\r\n\u2028\u2029\"");
            if (cut.AsSpan(from, end < 0 ? to - from : end).IndexOfAny('/', '\\') >= 0) return true;
        }
        return false;
    }

    // Built from the kept ranges in one pass, so each run keeps its writing system and properties.
    private static (ITsString Value, int Count) Cut(ITsString value, bool wholeValue, string place,
        List<MotifShippedName> unsure)
    {
        if (value?.Text is not { Length: > 0 } text) return (value!, 0);
        IReadOnlyList<(int Start, int Length)> folders;
        try { folders = MotifLocalPaths.Folders(text, wholeValue); }
        catch (TimeoutException)
        {
            unsure.Add(new MotifShippedName(MotifPublicationScan.LookKind, place));
            return (value, 0);
        }
        if (folders.Count == 0) return (value, 0);
        var builder = value.GetIncBldr();
        builder.Clear();
        var kept = 0;
        foreach (var (start, length) in folders)
        {
            if (start > kept) builder.AppendTsString(value.GetSubstring(kept, start));
            kept = start + length;
        }
        if (value.Length > kept) builder.AppendTsString(value.GetSubstring(kept, value.Length));
        var cut = builder.GetString();
        if (LeavesASeparator(cut.Text, folders)) unsure.Add(new MotifShippedName(MotifPublicationScan.LookKind, place));
        return (cut, folders.Count);
    }
}
