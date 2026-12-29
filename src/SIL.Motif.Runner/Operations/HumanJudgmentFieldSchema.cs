using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.Runner.Operations;

/// <summary>The state of the project's reserved human-judgment custom fields.</summary>
public enum HumanJudgmentFieldState
{
    /// <summary>At least one current reserved field is missing.</summary>
    Missing,

    /// <summary>Each current reserved field exists once with the required schema.</summary>
    Compatible,

    /// <summary>A current reserved field has an unsupported declaring class or schema.</summary>
    Incompatible,

    /// <summary>More than one metadata field uses a current reserved internal name.</summary>
    Ambiguous,

    /// <summary>The project still has the retired single-field format.</summary>
    OldFormat,
}

/// <summary>One reserved custom-field definition as read from LibLCM metadata.</summary>
public sealed record ReservedJudgmentFieldDefinition(
    int CacheFieldId,
    string Name,
    string DeclaringClass,
    string Type,
    bool IsCustom,
    int WritingSystemSelector,
    int DestinationClass,
    Guid ListRoot)
{
    /// <summary>True when this definition matches the required reserved-field schema.</summary>
    public bool IsCompatible => HumanJudgmentFieldSchema.IsCompatible(this);

    /// <summary>Describes the definition without relying on its cache-local field id.</summary>
    public string Description =>
        $"{DeclaringClass}.{Name} ({Type}, " +
        $"writing-system selector {WritingSystemSelector}, destination {DestinationClass}, list {ListRoot})";

    /// <summary>Detailed description including whether the field is custom.</summary>
    public string DetailedDescription =>
        $"{DeclaringClass}.{Name} ({Type}, custom={IsCustom}, " +
        $"writing-system selector={WritingSystemSelector}, destination={DestinationClass}, list={ListRoot})";
}

/// <summary>The reserved field definitions found in one loaded project.</summary>
public sealed record HumanJudgmentFieldInspection(
    HumanJudgmentFieldState State,
    IReadOnlyList<ReservedJudgmentFieldDefinition> DataFields,
    IReadOnlyList<ReservedJudgmentFieldDefinition> IdFields,
    IReadOnlyList<ReservedJudgmentFieldDefinition> OldFormatFields)
{
    /// <summary>All matching definitions in catalog order (data, id, old format).</summary>
    public IReadOnlyList<ReservedJudgmentFieldDefinition> Definitions =>
        [.. DataFields, .. IdFields, .. OldFormatFields];
}

/// <summary>Single schema owner for the reserved <c>RnGenericRec</c> custom fields storing Motif human judgments.</summary>
public static class HumanJudgmentFieldSchema
{
    /// <summary>The exact metadata name of the field holding the hash-sealed judgment data.</summary>
    public const string DataFieldName = "MotifJudgmentData";

    /// <summary>The exact metadata name of the field holding the visible judgment ID.</summary>
    public const string IdFieldName = "MotifJudgmentId";

    /// <summary>The metadata name of the retired single field that held a base64 marker.</summary>
    public const string OldFormatFieldName = "MotifHumanJudgment";

    /// <summary>The LibLCM class that declares the reserved fields.</summary>
    public const string DeclaringClass = "RnGenericRec";

    /// <summary>Both current reserved names, as initialization output reports them.</summary>
    public const string AllInternalNames = DataFieldName + ", " + IdFieldName;

    /// <summary>The label of the data field, which tells a person not to edit it.</summary>
    public const string DataUserLabel = "Motif data (do not edit)";

    /// <summary>The label of the visible ID field.</summary>
    public const string IdUserLabel = "Motif judgment ID";

    /// <summary>The required Cellar property type for every reserved judgment field.</summary>
    public const CellarPropertyType RequiredType = CellarPropertyType.String;

    /// <summary>The required writing-system selector for every reserved judgment field.</summary>
    public const int RequiredWritingSystemSelector = WritingSystemServices.kwsAnal;

    /// <summary>The required destination class id for every reserved judgment field.</summary>
    public const int RequiredDestinationClass = 0;

    /// <summary>The refusal message for a project that still has the retired single-field format.</summary>
    public const string OldFormatMessage =
        "This project holds Motif judgments in the old format. Delete Motif's test/demo judgment records and the " +
        OldFormatFieldName + " field in FieldWorks, then run project initialize again.";

    /// <summary>The current reserved fields created by project initialization.</summary>
    public static readonly IReadOnlyList<(string Name, string Label)> CurrentFields =
    [
        (DataFieldName, DataUserLabel),
        (IdFieldName, IdUserLabel),
    ];

    /// <summary>Whether <paramref name="fieldName"/> holds judgment payload data that publication scans report.</summary>
    public static bool IsPublicationTrackedField(string? fieldName) =>
        string.Equals(fieldName, DataFieldName, StringComparison.Ordinal) ||
        string.Equals(fieldName, OldFormatFieldName, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="definition"/> matches the required reserved custom-field schema.</summary>
    public static bool IsCompatible(ReservedJudgmentFieldDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return string.Equals(definition.DeclaringClass, DeclaringClass, StringComparison.Ordinal) &&
            string.Equals(definition.Type, RequiredType.ToString(), StringComparison.Ordinal) &&
            definition.IsCustom &&
            definition.WritingSystemSelector == RequiredWritingSystemSelector &&
            definition.DestinationClass == RequiredDestinationClass &&
            definition.ListRoot == Guid.Empty;
    }

    /// <summary>Finds every exact-name definition for all reserved fields and checks their persisted schema.</summary>
    public static HumanJudgmentFieldInspection Inspect(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var data = Find(metadata, DataFieldName);
        var id = Find(metadata, IdFieldName);
        var old = Find(metadata, OldFormatFieldName);
        var state = old.Length > 0 ? HumanJudgmentFieldState.OldFormat
            : data.Length > 1 || id.Length > 1 ? HumanJudgmentFieldState.Ambiguous
            : data.Concat(id).Any(definition => !definition.IsCompatible) ? HumanJudgmentFieldState.Incompatible
            : data.Length == 0 || id.Length == 0 ? HumanJudgmentFieldState.Missing
            : HumanJudgmentFieldState.Compatible;
        return new HumanJudgmentFieldInspection(state, data, id, old);
    }

    /// <summary>Resolves one required field id, throwing when the schema is unusable.</summary>
    public static int ResolveRequiredFieldId(LcmCache cache, string name)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        if (Find(metadata, OldFormatFieldName).Length != 0)
            throw new InvalidOperationException(OldFormatMessage);
        var fields = Find(metadata, name);
        if (fields.Length == 0)
            throw new InvalidOperationException(
                $"The reserved judgment field {name} is missing; run project initialize first.");
        if (fields.Length != 1)
            throw new InvalidOperationException(
                $"The reserved judgment field name {name} is ambiguous; resolve the project schema before authoring.");
        if (!fields[0].IsCompatible)
            throw new InvalidOperationException(
                $"The reserved judgment field {name} has an incompatible schema; resolve it before authoring.");
        return fields[0].CacheFieldId;
    }

    /// <summary>Returns the cache-local field id when exactly one definition uses <paramref name="name"/>, else null.</summary>
    public static int? TryFindSingleFieldId(LcmCache cache, string name)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var found = Find(metadata, name);
        return found.Length == 1 ? found[0].CacheFieldId : null;
    }

    /// <summary>Returns true when any metadata definition uses <paramref name="name"/>.</summary>
    public static bool HasField(LcmCache cache, string name)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        return metadata.GetFieldIds()
            .Any(flid => string.Equals(metadata.GetFieldName(flid), name, StringComparison.Ordinal));
    }

    /// <summary>Adds each missing current reserved field in its own closed, non-undoable unit of work.</summary>
    public static void CreateMissing(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Count == 0)
            throw new InvalidOperationException("The project has no analysis writing system.");

        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        foreach (var (name, label) in CurrentFields)
        {
            if (Find(metadata, name).Length != 0) continue;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                metadata.AddCustomField(
                    DeclaringClass,
                    name,
                    RequiredType,
                    RequiredDestinationClass,
                    label,
                    RequiredWritingSystemSelector,
                    Guid.Empty));
        }
    }

    private static ReservedJudgmentFieldDefinition[] Find(IFwMetaDataCacheManaged metadata, string name) =>
        metadata.GetFieldIds()
            .Where(flid => string.Equals(metadata.GetFieldName(flid), name, StringComparison.Ordinal))
            .Select(flid => new ReservedJudgmentFieldDefinition(
                flid,
                name,
                metadata.GetOwnClsName(flid),
                ((CellarPropertyType)metadata.GetFieldType(flid)).ToString(),
                metadata.IsCustom(flid),
                metadata.GetFieldWs(flid),
                metadata.GetDstClsId(flid),
                metadata.GetFieldListRoot(flid)))
            .ToArray();
}
