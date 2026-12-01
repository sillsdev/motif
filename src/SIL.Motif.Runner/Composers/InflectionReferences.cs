using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Composers;

/// <summary>An inflection-authoring reference to a category, stem name, feature or value the project does not have.</summary>
internal sealed class InflectionReferenceRefusal(string code, string construct, string fact, string id, string reason,
    params (string Key, string Value)[] more)
    : ProposalRefusalException(code, FailureReason.Refused, $"'{construct}': {reason}",
        more.Aggregate(new Dictionary<string, string> { [fact] = id }, (facts, item) => { facts[item.Key] = item.Value; return facts; }));

/// <summary>Resolves the objects an inflection-authoring intent names, refusing each missing one by name.</summary>
internal static class InflectionReferences
{
    public static IPartOfSpeech Category(LcmCache cache, CanonicalId id, string construct) =>
        Find<IPartOfSpeech>(cache, id, construct, RefusalCodes.InflectionUnknownCategory, "category", "a part of speech");

    public static IMoStemName StemName(LcmCache cache, CanonicalId id, string construct) =>
        Find<IMoStemName>(cache, id, construct, RefusalCodes.InflectionUnknownStemName, "stemName", "a stem name");

    public static IFsClosedFeature Feature(LcmCache cache, CanonicalId id, string construct) =>
        Find<IFsClosedFeature>(cache, id, construct, RefusalCodes.InflectionUnknownFeature, "feature",
            "a closed morphosyntactic feature");

    public static IFsSymFeatVal Value(LcmCache cache, IFsClosedFeature feature, CanonicalId id, string construct)
    {
        var value = Find<IFsSymFeatVal>(cache, id, construct, RefusalCodes.InflectionUnknownFeatureValue, "value",
            "a feature value");
        if (!feature.ValuesOC.Contains(value))
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionUnknownFeatureValue, construct, "value", id.Value,
                $"'{id.Value}' is not a value of feature '{CanonicalId.FromGuid(feature.Guid).Value}'.");
        return value;
    }

    private static T Find<T>(LcmCache cache, CanonicalId id, string construct, string code, string fact, string noun)
        where T : class, ICmObject
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found))
            throw new InflectionReferenceRefusal(code, construct, fact, id.Value, $"'{id.Value}' is not in this project.");
        return found as T ?? throw new InflectionReferenceRefusal(code, construct, fact, id.Value,
            $"'{id.Value}' is a {found.ClassName}, not {noun}.");
    }
}
