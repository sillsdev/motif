using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Application;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>Binds deletion to the complete live owned graph and every native or custom incoming reference.</summary>
public static class OwnedGraphGuard
{
    public static ICmObject[] Members(ICmObject root) => root.AllOwnedObjects.Prepend(root).DistinctBy(item => item.Guid).OrderBy(item => item.Guid).ToArray();

    public static string Digest(LcmCache cache, ICmObject root) => Digest(cache, Members(root), savedOnly: false);

    /// <summary>
    /// The digest of what saving and reopening the project keeps: no Time field, and an empty string reads as none,
    /// so a Dry Run's file copy and the live project agree.
    /// </summary>
    internal static string SavedDigest(LcmCache cache, IReadOnlyList<ICmObject> items) => Digest(cache, items, savedOnly: true);

    private static string Digest(LcmCache cache, IReadOnlyList<ICmObject> items, bool savedOnly)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var rows = items.Select(item => new
        {
            item.Guid, item.ClassName, owner = item.Owner?.Guid,
            fields = metadata.GetFields(item.ClassID, true, -1).Where(flid =>
                    metadata.GetOwnClsId(flid) != 0 && !((IFwMetaDataCache)metadata).get_IsVirtual(flid) &&
                    !(savedOnly && (CellarPropertyType)metadata.GetFieldType(flid) == CellarPropertyType.Time))
                .Order().Select(flid => new { flid, value = ReadValue(cache, item, flid, (CellarPropertyType)metadata.GetFieldType(flid), savedOnly) }).ToArray(),
        }).ToArray();
        return Hash(JsonSerializer.Serialize(rows));
    }

    public static string ReferenceDigest(LcmCache cache, ICmObject root) => Digest(References(cache, root));

    internal static string Digest(ReferenceRow[] references) => Hash(JsonSerializer.Serialize(references));

    public static void RequireNoExternalReferences(LcmCache cache, ICmObject root)
    {
        var references = References(cache, root);
        if (references.Length == 0) return;
        throw new InvalidOperationException("Deletion would leave incoming references: " + string.Join("; ", references.Select(row =>
            $"{row.SourceClass} {row.Source}.{row.Field}{(row.Ordinal is { } ordinal ? $"[{ordinal}]" : "")} -> {row.Target}: {Remedy(row.SourceClass)}")));
    }

    private static string Remedy(string sourceClass) => sourceClass switch
    {
        "MoAlloAdhocProhib" or "MoMorphAdhocProhib" => "use compose-edit-adhoc-prohibition-references or compose-delete-adhoc-prohibition",
        "WfiMorphBundle" => "retarget ordinary bundle references with retire-allomorph; for a process bundle, remove the analysis with remove-analysis",
        "MoDeriv" or "MoCompoundRuleApp" => "remove or retarget the stored compound/derivation reference in FieldWorks before composing deletion",
        _ => "remove or retarget this native/custom reference in FieldWorks before composing deletion",
    };

    internal static ReferenceRow[] References(LcmCache cache, ICmObject root) => References(cache, [root])[0];

    /// <summary>The incoming references of each root, from outside that root's own graph, in one pass over the project.</summary>
    internal static ReferenceRow[][] References(LcmCache cache, IReadOnlyList<ICmObject> roots,
        IReadOnlyDictionary<Guid, HashSet<int>>? mergeSurvivors = null)
    {
        if (roots.Count == 0) return [];
        var targets = new Dictionary<int, (ICmObject Item, List<int> Roots)>();
        for (var at = 0; at < roots.Count; at++)
        foreach (var item in Members(roots[at]))
        {
            if (!targets.TryGetValue(item.Hvo, out var target)) targets.Add(item.Hvo, target = (item, []));
            target.Roots.Add(at);
        }
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var results = roots.Select(_ => new List<ReferenceRow>()).ToArray();
        var fieldsByClass = new Dictionary<int, (int Flid, CellarPropertyType Type, string Name)[]>();
        foreach (var source in cache.ServiceLocator.ObjectRepository.AllInstances())
        foreach (var (flid, type, name) in ReferenceFields(source))
        {
            if (type is CellarPropertyType.ReferenceAtomic)
                Add(cache.DomainDataByFlid.get_ObjectProp(source.Hvo, flid), null);
            else
                for (var index = 0; index < cache.DomainDataByFlid.get_VecSize(source.Hvo, flid); index++)
                    Add(cache.DomainDataByFlid.get_VecItem(source.Hvo, flid, index), type == CellarPropertyType.ReferenceSequence ? index : null);

            void Add(int target, int? ordinal)
            {
                if (!targets.TryGetValue(target, out var value)) return;
                var row = new ReferenceRow(CanonicalId.FromGuid(source.Guid).Value, source.ClassName, name, ordinal,
                    CanonicalId.FromGuid(value.Item.Guid).Value);
                var own = targets.TryGetValue(source.Hvo, out var member) ? member.Roots : null;
                foreach (var at in value.Roots)
                {
                    if (own?.Contains(at) == true) continue;
                    // For a merge, bind only links from inside the survivor or a lexical relation sharing it.
                    if (mergeSurvivors is not null && mergeSurvivors.TryGetValue(roots[at].Guid, out var survivor) &&
                        !survivor.Contains(source.Hvo) &&
                        !(source is ILexReference relation && relation.TargetsRS.Any(item => survivor.Contains(item.Hvo))))
                        continue;
                    results[at].Add(row);
                }
            }
        }
        return results.Select(result => result.OrderBy(row => row.Source, StringComparer.Ordinal).ThenBy(row => row.Field, StringComparer.Ordinal)
            .ThenBy(row => row.Ordinal).ThenBy(row => row.Target, StringComparer.Ordinal).ToArray()).ToArray();

        (int Flid, CellarPropertyType Type, string Name)[] ReferenceFields(ICmObject source)
        {
            if (fieldsByClass.TryGetValue(source.ClassID, out var known)) return known;
            return fieldsByClass[source.ClassID] = metadata.GetFields(source.ClassID, true, -1)
                .Where(flid => !((IFwMetaDataCache)metadata).get_IsVirtual(flid))
                .Select(flid => (flid, type: (CellarPropertyType)metadata.GetFieldType(flid), name: metadata.GetFieldName(flid)))
                .Where(field => field.type is CellarPropertyType.ReferenceAtomic or CellarPropertyType.ReferenceSequence
                        or CellarPropertyType.ReferenceCollection &&
                    !(source is ILexEntry or ILexDb && field.name is "AllAllomorphs" or "AllPossibleAllomorphs"))
                .ToArray();
        }
    }

    private static object? ReadValue(LcmCache cache, ICmObject item, int flid, CellarPropertyType type, bool savedOnly)
    {
        var data = (ISilDataAccessManaged)cache.DomainDataByFlid;
        string? Identity(int hvo) => hvo == 0 ? null : CanonicalId.FromGuid(cache.ServiceLocator.ObjectRepository.GetObject(hvo).Guid).Value;
        switch (type)
        {
            case CellarPropertyType.Boolean: return data.get_BooleanProp(item.Hvo, flid);
            case CellarPropertyType.Integer: return data.get_IntProp(item.Hvo, flid);
            case CellarPropertyType.Time: return data.get_TimeProp(item.Hvo, flid);
            case CellarPropertyType.Guid: return data.get_GuidProp(item.Hvo, flid);
            case CellarPropertyType.Unicode: return data.get_UnicodeProp(item.Hvo, flid);
            case CellarPropertyType.GenDate:
                var date = data.get_GenDateProp(item.Hvo, flid);
                return new { date.Year, date.Month, date.Day, precision = (int)date.Precision, date.IsAD };
            case CellarPropertyType.Binary:
                var name = cache.MetaDataCacheAccessor.GetFieldName(flid);
                if (item.GetType().GetProperty(name)?.PropertyType == typeof(ITsTextProps))
                    return Properties((ITsTextProps?)data.get_UnknownProp(item.Hvo, flid));
                data.get_Binary(item.Hvo, flid, out byte[] bytes);
                return bytes is null ? null : Convert.ToBase64String(bytes);
            case CellarPropertyType.String: return Saved(data.get_StringProp(item.Hvo, flid));
            case CellarPropertyType.MultiString:
            case CellarPropertyType.MultiUnicode:
                var multi = data.get_MultiStringProp(item.Hvo, flid);
                return Enumerable.Range(0, multi.StringCount).Select(index =>
                {
                    var text = multi.GetStringFromIndex(index, out var ws);
                    return new { ws = cache.WritingSystemFactory.GetStrFromWs(ws), value = Saved(text) };
                }).Where(row => !savedOnly || row.value is not null).OrderBy(row => row.ws, StringComparer.Ordinal).ToArray();
            case CellarPropertyType.OwningAtomic:
            case CellarPropertyType.ReferenceAtomic: return Identity(data.get_ObjectProp(item.Hvo, flid));
            case CellarPropertyType.OwningCollection:
            case CellarPropertyType.OwningSequence:
            case CellarPropertyType.ReferenceCollection:
            case CellarPropertyType.ReferenceSequence:
                var ids = Enumerable.Range(0, data.get_VecSize(item.Hvo, flid))
                    .Select(index => Identity(data.get_VecItem(item.Hvo, flid, index))).ToArray();
                return type is CellarPropertyType.OwningCollection or CellarPropertyType.ReferenceCollection ? ids.Order(StringComparer.Ordinal).ToArray() : ids;
            default: throw new InvalidOperationException($"Cannot bind deletion of {item.ClassName}: unsupported field {flid} ({type}).");
        }

        object? Saved(ITsString? text) => savedOnly && text?.Length is null or 0 ? null : Rich(text);
    }

    private static object? Rich(ITsString? text) => text is null ? null : new
    {
        text.Text,
        runs = Enumerable.Range(0, text.RunCount).Select(index =>
        {
            var properties = text.get_Properties(index);
            return new { text = text.get_RunText(index), integers = Integers(properties), strings = Strings(properties) };
        }).ToArray(),
    };

    private static object? Properties(ITsTextProps? properties) =>
        properties is null ? null : new { integers = Integers(properties), strings = Strings(properties) };

    private static object[] Integers(ITsTextProps properties) => Enumerable.Range(0, properties.IntPropCount).Select(property =>
    {
        var variation = properties.GetIntProp(property, out var type, out var number);
        return new { type, variation, number };
    }).OrderBy(row => row.type).ToArray<object>();

    private static object[] Strings(ITsTextProps properties) => Enumerable.Range(0, properties.StrPropCount).Select(property =>
    {
        var value = properties.GetStrProp(property, out var type);
        return new { type, value };
    }).OrderBy(row => row.type).ToArray<object>();

    private static string Hash(string value) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    internal sealed record ReferenceRow(string Source, string SourceClass, string Field, int? Ordinal, string Target);
}
