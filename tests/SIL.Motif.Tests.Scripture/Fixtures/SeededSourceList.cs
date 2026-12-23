using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Scripture;

namespace SIL.Motif.Tests.Scripture;

/// <summary>
/// Test code only: writes a "Motif Sources" list straight into an open project, the way the GDR fixtures write theirs.
/// The product never writes this list from here; its writes are Motif operations.
/// </summary>
internal static class SeededSourceList
{
    /// <summary>One item to write; null kind or versification leaves that custom field empty.</summary>
    public sealed record Item(string Id, string Name, string Context, string? Kind, string? Versification, string? Status = null,
        string? Path = null, string? Origin = null, string? Licence = null, string? Filter = null);

    /// <summary>Adds the two custom fields once.</summary>
    public static void AddFields(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        foreach (var name in new[] { SourceListFormat.KindField, SourceListFormat.VersificationField, SourceListFormat.StatusField,
            SourceListFormat.OriginField, SourceListFormat.LicenceField, SourceListFormat.FilterField, SourceListFormat.PathField })
        {
            if (metadata.GetFieldIds().Any(flid => metadata.GetFieldName(flid) == name)) continue;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                metadata.AddCustomField(SourceListFormat.FieldOwnerClass, name, CellarPropertyType.String, 0, name,
                    WritingSystemServices.kwsAnal, Guid.Empty));
        }
    }

    /// <summary>Adds a list named "Motif Sources" holding the items; with no items it is an empty list.</summary>
    public static void AddList(LcmCache cache, params Item[] items) => Write(cache, withFields: true, items);

    /// <summary>Registers one word-list Source holding <paramref name="words"/>, so that a Trial has a corpus.</summary>
    public static void RegisterWords(LcmCache cache, string fwDataPath, params string[] words)
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fwDataPath)!, "corpora");
        System.IO.Directory.CreateDirectory(folder);
        System.IO.File.WriteAllLines(System.IO.Path.Combine(folder, "registered-words.txt"), words);
        AddList(cache, new Item("REG", "Registered words", "", "word-list", null, null, Path: "registered-words.txt"));
    }

    /// <summary>As <see cref="AddList"/> but the project gets no custom fields, as when a person made the list in FieldWorks.</summary>
    public static void AddListWithoutFields(LcmCache cache, params Item[] items) => Write(cache, withFields: false, items);

    /// <summary>As <see cref="AddList"/> but the list has the given name and creation time, as the Send/Receive repair leaves a second copy ("Motif Sources1").</summary>
    public static void AddNamedList(LcmCache cache, string listName, DateTime created, params Item[] items) =>
        Write(cache, withFields: true, items, listName, created);

    private static void Write(LcmCache cache, bool withFields, Item[] items, string? listName = null, DateTime? created = null)
    {
        if (withFields) AddFields(cache);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var kindField = metadata.GetFieldIds().FirstOrDefault(flid => metadata.GetFieldName(flid) == SourceListFormat.KindField);
        var versificationField = metadata.GetFieldIds().FirstOrDefault(flid => metadata.GetFieldName(flid) == SourceListFormat.VersificationField);
        var statusField = metadata.GetFieldIds().FirstOrDefault(flid => metadata.GetFieldName(flid) == SourceListFormat.StatusField);
        int Field(string name) => metadata.GetFieldIds().FirstOrDefault(flid => metadata.GetFieldName(flid) == name);
        var analysis = cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            cache.LangProject.CheckListsOC.Add(list);
            list.Name.set_String(analysis, listName ?? SourceListFormat.ListName);
            if (created is { } at) list.DateCreated = at;
            foreach (var item in items)
            {
                var possibility = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                list.PossibilitiesOS.Add(possibility);
                possibility.Name.set_String(analysis, item.Name);
                if (item.Id.Length > 0) possibility.Abbreviation.set_String(analysis, item.Id);
                possibility.Description.set_String(analysis, TsStringUtils.MakeString(item.Context, analysis));
                if (item.Kind is not null && kindField != 0)
                    cache.DomainDataByFlid.SetString(possibility.Hvo, kindField, TsStringUtils.MakeString(item.Kind, analysis));
                if (item.Versification is not null && versificationField != 0)
                    cache.DomainDataByFlid.SetString(possibility.Hvo, versificationField, TsStringUtils.MakeString(item.Versification, analysis));
                if (item.Status is not null && statusField != 0)
                    cache.DomainDataByFlid.SetString(possibility.Hvo, statusField, TsStringUtils.MakeString(item.Status, analysis));
                foreach (var (name, value) in new[]
                {
                    (SourceListFormat.PathField, item.Path), (SourceListFormat.OriginField, item.Origin),
                    (SourceListFormat.LicenceField, item.Licence), (SourceListFormat.FilterField, item.Filter),
                })
                    if (value is not null && Field(name) != 0)
                        cache.DomainDataByFlid.SetString(possibility.Hvo, Field(name), TsStringUtils.MakeString(value, analysis));
            }
        });
    }
}
