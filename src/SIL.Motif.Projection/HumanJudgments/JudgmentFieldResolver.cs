using SIL.LCModel;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Projection.HumanJudgments;

/// <summary>The capability found for the project's reserved human-judgment field.</summary>
public enum HumanJudgmentFieldCapability
{
    /// <summary>The reserved String field is available with the required schema.</summary>
    Available,

    /// <summary>Project initialization has not created the reserved field.</summary>
    Missing,

    /// <summary>The reserved name exists, but its owner or schema is incompatible.</summary>
    Incompatible,

    /// <summary>More than one field uses a reserved internal name.</summary>
    Ambiguous,

    /// <summary>The project still has the single-field format that held a base64 marker.</summary>
    OldFormat,

    /// <summary>The field is valid, but the project has no Research Notebook.</summary>
    NotebookUnavailable,
}

/// <summary>The metadata signature used to validate the reserved field without a field GUID.</summary>
public sealed record HumanJudgmentFieldSignature(
    string DeclaringClass,
    string Type,
    bool IsCustom,
    int WritingSystemSelector,
    int DestinationClass,
    Guid ListRoot);

/// <summary>The result of resolving the project's reserved custom field by its internal name.</summary>
public sealed record HumanJudgmentFieldResolution(
    HumanJudgmentFieldCapability Capability,
    string Message,
    HumanJudgmentFieldSignature? Signature)
{
    /// <summary>The current cache-local id of the data field, never a portable identity.</summary>
    internal int CacheFieldId { get; init; }

    /// <summary>The current cache-local id of the visible ID field, never a portable identity.</summary>
    internal int IdFieldId { get; init; }
}

/// <summary>Finds the initialized Notebook field by exact internal name and verifies its complete schema.</summary>
public static class HumanJudgmentFieldResolver
{
    /// <summary>Resolves the installed fields without relying on local field ids or user labels.</summary>
    public static HumanJudgmentFieldResolution Resolve(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var inspection = HumanJudgmentFieldSchema.Inspect(cache);
        if (inspection.OldFormatFields.Count > 0)
            return new(HumanJudgmentFieldCapability.OldFormat, HumanJudgmentFieldSchema.OldFormatMessage, null);
        if (inspection.DataFields.Count > 1 || inspection.IdFields.Count > 1)
        {
            var (name, count) = inspection.DataFields.Count > 1
                ? (HumanJudgmentFieldSchema.DataFieldName, inspection.DataFields.Count)
                : (HumanJudgmentFieldSchema.IdFieldName, inspection.IdFields.Count);
            return new(HumanJudgmentFieldCapability.Ambiguous,
                $"The project contains {count} definitions named {name}; only one is supported.", null);
        }

        var data = inspection.DataFields.Count == 1 ? inspection.DataFields[0] : null;
        var id = inspection.IdFields.Count == 1 ? inspection.IdFields[0] : null;
        if (data is not null && !data.IsCompatible)
            return new(HumanJudgmentFieldCapability.Incompatible,
                $"The {HumanJudgmentFieldSchema.DataFieldName} field has an unsupported schema: {data.DetailedDescription}.",
                ToSignature(data));
        if (id is not null && !id.IsCompatible)
            return new(HumanJudgmentFieldCapability.Incompatible,
                $"The {HumanJudgmentFieldSchema.IdFieldName} field has an unsupported schema: {id.DetailedDescription}.",
                ToSignature(id));
        if (data is null || id is null)
            return new(HumanJudgmentFieldCapability.Missing,
                $"Project initialization is required because {HumanJudgmentFieldSchema.DeclaringClass}." +
                $"{(data is null ? HumanJudgmentFieldSchema.DataFieldName : HumanJudgmentFieldSchema.IdFieldName)} is missing.",
                null);

        return new HumanJudgmentFieldResolution(HumanJudgmentFieldCapability.Available,
            $"{HumanJudgmentFieldSchema.DeclaringClass}.{HumanJudgmentFieldSchema.DataFieldName} and " +
            $"{HumanJudgmentFieldSchema.DeclaringClass}.{HumanJudgmentFieldSchema.IdFieldName} are available.",
            ToSignature(data))
        { CacheFieldId = data.CacheFieldId, IdFieldId = id.CacheFieldId };
    }

    private static HumanJudgmentFieldSignature ToSignature(ReservedJudgmentFieldDefinition definition) => new(
        definition.DeclaringClass,
        definition.Type,
        definition.IsCustom,
        definition.WritingSystemSelector,
        definition.DestinationClass,
        definition.ListRoot);
}
