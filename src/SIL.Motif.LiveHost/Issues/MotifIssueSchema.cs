using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>Whether a project holds everything a Motif issue record needs.</summary>
public enum MotifIssueSchemaState
{
    /// <summary>Some field, the Notebook, its record types list or the issue record type is absent.</summary>
    Missing,

    /// <summary>Every reserved field, the Notebook and the issue record type are present and well formed.</summary>
    Compatible,

    /// <summary>A reserved name or the fixed record-type guid is already used for something else.</summary>
    Incompatible,

    /// <summary>A reserved field name is defined more than once.</summary>
    Ambiguous,
}

/// <summary>The field ids of the five reserved fields in one project.</summary>
public sealed record MotifIssueFieldIds(int Number, int Status, int Parent, int Position, int Data);

/// <summary>The reserved fields and record type that make a Notebook record a Motif issue; the one place they are listed.</summary>
public static class MotifIssueSchema
{
    /// <summary>The display number, digits only; an issue is recognised by this field being filled.</summary>
    public const string NumberField = "MotifIssueNumber";

    /// <summary>open, done, answered or dropped.</summary>
    public const string StatusField = "MotifIssueStatus";

    /// <summary>The parent record's guid, empty for a top-level issue.</summary>
    public const string ParentField = "MotifIssueParent";

    /// <summary>The position among its siblings: an integer, compared as a number.</summary>
    public const string PositionField = "MotifIssuePos";

    /// <summary>Machine-written block holding scope, words, links, labels, closure text and author.</summary>
    public const string DataField = "MotifIssueData";

    /// <summary>The LibLCM class that declares every reserved field.</summary>
    public const string DeclaringClass = "RnGenericRec";

    /// <summary>The name of the Notebook record type issue records carry.</summary>
    public const string RecordTypeName = "Motif issue";

    /// <summary>The abbreviation of the issue record type.</summary>
    public const string RecordTypeAbbreviation = "MI";

    /// <summary>The same on every machine, so two clones that each create the type merge to one.</summary>
    public static readonly Guid RecordTypeGuid = Guid.Parse("5d0c6f1e-3b7a-4c52-9a11-0c1f2e3d4b5a");

    /// <summary>Each reserved field with the label FieldWorks shows for it.</summary>
    public static readonly IReadOnlyList<(string Name, string Label)> Fields =
    [
        (NumberField, "Motif issue number"),
        (StatusField, "Motif issue status"),
        (ParentField, "Motif issue parent (do not edit)"),
        (PositionField, "Motif issue position (do not edit)"),
        (DataField, "Motif issue data (do not edit)"),
    ];

    /// <summary>Checks the fields, the Notebook and the record type without writing.</summary>
    public static MotifIssueSchemaState Inspect(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var missing = false;
        foreach (var (name, _) in Fields)
        {
            var found = Find(metadata, name);
            if (found.Length > 1) return MotifIssueSchemaState.Ambiguous;
            if (found.Length == 0) missing = true;
            else if (!IsCompatible(metadata, found[0])) return MotifIssueSchemaState.Incompatible;
        }

        var owner = cache.ServiceLocator.ObjectRepository;
        if (owner.TryGetObject(RecordTypeGuid, out var existing))
        {
            var list = cache.LangProject.ResearchNotebookOA?.RecTypesOA;
            if (existing is not ICmPossibility || list is null || !IsOwnedBy(existing, list))
                return MotifIssueSchemaState.Incompatible;
        }
        else
        {
            missing = true;
        }

        return missing ? MotifIssueSchemaState.Missing : MotifIssueSchemaState.Compatible;
    }

    /// <summary>The field id of the issue number when the project has exactly one well-formed one, else null.</summary>
    public static int? TryResolveNumberField(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var found = Find(metadata, NumberField);
        return found.Length == 1 && IsCompatible(metadata, found[0]) ? found[0] : null;
    }

    /// <summary>The field ids of every reserved field when each is present and well formed exactly once, else null.</summary>
    public static MotifIssueFieldIds? TryResolveFields(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var ids = new int[Fields.Count];
        for (var index = 0; index < ids.Length; index++)
        {
            var found = Find(metadata, Fields[index].Name);
            if (found.Length != 1 || !IsCompatible(metadata, found[0])) return null;
            ids[index] = found[0];
        }

        return new MotifIssueFieldIds(ids[0], ids[1], ids[2], ids[3], ids[4]);
    }

    /// <summary>True when the record's reserved number field is filled.</summary>
    public static bool IsIssueRecord(LcmCache cache, IRnGenericRec record, int? numberField) =>
        numberField is { } flid &&
        !string.IsNullOrEmpty(cache.DomainDataByFlid.get_StringProp(record.Hvo, flid)?.Text);

    /// <summary>Adds what is missing: each field in its own non-undoable unit, then the Notebook data in one.</summary>
    public static void Create(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        foreach (var (name, label) in Fields)
        {
            if (Find(metadata, name).Length != 0) continue;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                metadata.AddCustomField(
                    DeclaringClass, name, CellarPropertyType.String, destinationClass: 0, label,
                    WritingSystemServices.kwsAnal, Guid.Empty));
        }

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var language = cache.LangProject;
            language.ResearchNotebookOA ??= cache.ServiceLocator.GetInstance<IRnResearchNbkFactory>().Create();
            var notebook = language.ResearchNotebookOA;
            notebook.RecTypesOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            if (cache.ServiceLocator.ObjectRepository.TryGetObject(RecordTypeGuid, out _)) return;
            var type = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>()
                .Create(RecordTypeGuid, notebook.RecTypesOA);
            var ws = cache.DefaultAnalWs;
            type.Name.set_String(ws, TsStringUtils.MakeString(RecordTypeName, ws));
            type.Abbreviation.set_String(ws, TsStringUtils.MakeString(RecordTypeAbbreviation, ws));
        });
    }

    private static int[] Find(IFwMetaDataCacheManaged metadata, string name) => metadata.GetFieldIds()
        .Where(flid => string.Equals(metadata.GetFieldName(flid), name, StringComparison.Ordinal))
        .ToArray();

    private static bool IsCompatible(IFwMetaDataCacheManaged metadata, int flid) =>
        string.Equals(metadata.GetOwnClsName(flid), DeclaringClass, StringComparison.Ordinal) &&
        (CellarPropertyType)metadata.GetFieldType(flid) == CellarPropertyType.String &&
        metadata.IsCustom(flid) &&
        metadata.GetFieldWs(flid) == WritingSystemServices.kwsAnal &&
        metadata.GetDstClsId(flid) == 0 &&
        metadata.GetFieldListRoot(flid) == Guid.Empty;

    private static bool IsOwnedBy(ICmObject item, ICmObject list)
    {
        for (var owner = item.Owner; owner is not null; owner = owner.Owner)
            if (owner == list) return true;
        return false;
    }
}
