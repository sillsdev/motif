using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.Scripture;

/// <summary>
/// Reads the "Motif Sources" list from an open project copy, as <c>GdrReader</c> reads the Grammar Design Records.
/// It never opens a unit of work. See <see cref="SourceListFormat"/> for where each field lives.
/// </summary>
public static class SourceList
{
    /// <summary>
    /// The Sources in list order; empty when the project has no such list. A malformed item comes back with its
    /// <see cref="SourceListEntry.Error"/> set. A Removed Source is returned with <see cref="SourceListEntry.Status"/> Removed so callers can hide it. Throws <see cref="SourceListAmbiguousException"/> when two lists carry the name.
    /// </summary>
    public static IReadOnlyList<SourceListEntry> Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var lists = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances()
            .Where(candidate => Texts(candidate.Name).Any(name => name == SourceListFormat.ListName)).ToArray();
        if (lists.Length > 1)
            throw new SourceListAmbiguousException(
                $"{lists.Length} possibility lists are named '{SourceListFormat.ListName}'. Rename or remove all but one in FieldWorks.");
        if (lists.Length == 0) return [];

        var kindField = FindField(cache, SourceListFormat.KindField);
        var versificationField = FindField(cache, SourceListFormat.VersificationField);
        var statusField = FindField(cache, SourceListFormat.StatusField);
        var extras = new[] { SourceListFormat.OriginField, SourceListFormat.LicenceField, SourceListFormat.FilterField, SourceListFormat.PathField }
            .Select(name => FindField(cache, name)).ToArray();
        var entries = lists[0].PossibilitiesOS.Select(item => ReadItem(cache, item, kindField, versificationField, statusField, extras)).ToArray();

        // A repeated id would make "which Source?" a guess, so every item that repeats one is unusable.
        var repeated = entries.Where(entry => entry.Id.Length > 0).GroupBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return entries.Select(entry => entry.IsValid && repeated.Contains(entry.Id)
            ? entry with { Context = null, Error = $"The id '{entry.Id}' is used by more than one Source." }
            : entry).ToArray();
    }

    private static SourceListEntry ReadItem(LcmCache cache, ICmPossibility item, int kindField, int versificationField, int statusField, int[] extras)
    {
        var id = Real(item.Abbreviation, cache.DefaultAnalWs).Trim();
        var name = Real(item.Name, cache.DefaultAnalWs);
        var contextText = Real(item.Description, cache.DefaultAnalWs).Trim();
        var kindText = Custom(cache, item, kindField);
        var versificationName = Custom(cache, item, versificationField);
        var statusText = Custom(cache, item, statusField);

        var status = SourceStatus.Active;
        var statusKnown = statusText.Length == 0
            || (Enum.TryParse(statusText, ignoreCase: true, out status) && Enum.IsDefined(status));

        var origin = Custom(cache, item, extras[0]);
        var licence = Custom(cache, item, extras[1]);
        var filter = Custom(cache, item, extras[2]);
        var path = Custom(cache, item, extras[3]);

        SourceListEntry Bad(SourceKind kind, string error) =>
            new(id, name, kind, contextText, versificationName, null, error, status, origin, licence, filter, path);

        if (!statusKnown)
            return Bad(SourceKind.Paratext, $"The Source status '{statusText}' is not known. Use Active or Removed.");

        SourceKind kind;
        if (kindText.Length == 0) kind = SourceKind.Paratext;
        else if (!SourceListFormat.TryParseKind(kindText, out kind))
            return Bad(SourceKind.Paratext, $"The Source kind '{kindText}' is not known. Use {string.Join(", ", SourceListFormat.KindTexts)}.");

        if (id.Length == 0) return Bad(kind, "The Source has no id. Write one in its Abbreviation.");
        if (kind != SourceKind.Paratext)
            return path.Length == 0
                ? Bad(kind, $"The Source '{id}' has no path. Write the folder or file of its material in its Path field.")
                : new(id, name, kind, contextText, versificationName, null, null, status, origin, licence, filter, path);
        if (versificationName.Length == 0)
            return Bad(kind, $"The Source '{id}' has no versification. Use one of: {string.Join(", ", SourceListFormat.Versifications.Keys)}.");
        if (!SourceListFormat.Versifications.TryGetValue(versificationName, out var versification))
            return Bad(kind, $"The versification '{versificationName}' is not known. Use one of: {string.Join(", ", SourceListFormat.Versifications.Keys)}.");
        if (!ScriptureContext.TryParse(contextText, versification, out var context, out var error))
            return Bad(kind, $"The Context of '{id}' is not valid. {error}");
        return new(id, name, kind, contextText, versificationName, context, null, status);
    }

    private static IEnumerable<string> Texts(IMultiAccessorBase text) =>
        text.AvailableWritingSystemIds.Select(ws => text.get_String(ws).Text ?? "");

    private static string Real(IMultiAccessorBase text, int preferredWs)
    {
        var preferred = preferredWs == 0 ? null : text.get_String(preferredWs).Text;
        return !string.IsNullOrEmpty(preferred)
            ? preferred
            : Texts(text).FirstOrDefault(value => value.Length > 0) ?? "";
    }

    internal static int FindField(LcmCache cache, string name)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        foreach (var flid in metadata.GetFieldIds())
            if (metadata.GetFieldName(flid) == name && metadata.GetOwnClsName(flid) == SourceListFormat.FieldOwnerClass)
                return flid;
        return 0;
    }

    private static string Custom(LcmCache cache, ICmPossibility item, int flid)
    {
        if (flid == 0) return "";
        try { return cache.DomainDataByFlid.get_StringProp(item.Hvo, flid)?.Text?.Trim() ?? ""; }
        catch (ArgumentOutOfRangeException) { return ""; } // an unset field asks for an empty string in a writing system the project lacks
    }
}
