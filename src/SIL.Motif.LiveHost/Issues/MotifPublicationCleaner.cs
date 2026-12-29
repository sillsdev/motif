using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>Cuts from a private project copy what names a person or a machine and can be cut without loss.</summary>
public static class MotifPublicationCleaner
{
    private const int PlaceLimit = 10;

    // Each cleaner gives one place for every thing it cuts.
    private static readonly (string Kind, Func<LcmCache, IEnumerable<string>> Clean)[] Cleaners =
    [
        ("source-path", SourcePaths),
        ("note-path", NotePaths),
        ("apply-message", cache => ApplyRecords(cache, description: true)),
        ("apply-user", cache => ApplyRecords(cache, description: false)),
    ];

    /// <summary>Cleans the copy and counts what was cut, by kind.</summary>
    public static IReadOnlyList<PublishCleaned> Clean(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var cleaned = new List<PublishCleaned>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var (kind, clean) in Cleaners)
            {
                var places = clean(cache).ToList();
                if (places.Count > 0)
                    cleaned.Add(new PublishCleaned(kind, places.Count, places.Distinct().Take(PlaceLimit).ToList()));
            }
        });
        return cleaned;
    }

    private static IEnumerable<string> SourcePaths(LcmCache cache)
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
                    var (cut, count) = Cut(data.get_StringProp(item.Hvo, flid), wholeValue: true);
                    if (count == 0) continue;
                    data.SetString(item.Hvo, flid, cut);
                    for (var index = 0; index < count; index++) yield return place;
                }
                else if (type is CellarPropertyType.MultiString or CellarPropertyType.MultiUnicode)
                {
                    foreach (var (ws, value) in Alternatives(data.get_MultiStringProp(item.Hvo, flid)))
                    {
                        var (cut, count) = Cut(value, wholeValue: true);
                        if (count == 0) continue;
                        data.SetMultiStringAlt(item.Hvo, flid, ws, cut);
                        for (var index = 0; index < count; index++) yield return place;
                    }
                }
            }
        }
    }

    private static IEnumerable<string> NotePaths(LcmCache cache)
    {
        foreach (var note in cache.ServiceLocator.GetInstance<INoteRepository>().AllInstances())
            foreach (var (ws, value) in Alternatives(note.Content))
            {
                var (cut, count) = Cut(value, wholeValue: false);
                if (count == 0) continue;
                note.Content.set_String(ws, cut);
                for (var index = 0; index < count; index++) yield return $"field Content of Note record {note.Guid}";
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

    // Built from the kept ranges in one pass, so each run keeps its writing system and properties.
    private static (ITsString Value, int Count) Cut(ITsString value, bool wholeValue)
    {
        if (value?.Text is not { Length: > 0 } text) return (value!, 0);
        var folders = MotifLocalPaths.Folders(text, wholeValue);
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
        return (builder.GetString(), folders.Count);
    }
}
