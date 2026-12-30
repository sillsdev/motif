using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class BaselineSemanticDigestParityTests(PristineProjectFixture pristine)
{
    [Fact]
    public void CompiledDelegateDigestMatchesReflectionReferenceByteForByte()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var stem = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            var entryFactory = cache.ServiceLocator.GetInstance<ILexEntryFactory>();
            for (var i = 0; i < 12; i++)
            {
                var entry = entryFactory.Create(stem,
                    TsStringUtils.MakeString($"word{i}", cache.DefaultVernWs),
                    $"gloss {i}", new SandboxGenericMSA { MsaType = MsaType.kStem });
                entry.Bibliography.set_String(cache.DefaultAnalWs, $"bib-{i}");
                if (i % 2 == 0)
                    entry.Comment.set_String(cache.DefaultAnalWs, $"comment \"quoted\" \\ {i} \u00e9");
            }
        });

        var expected = ComputeReference(cache);
        var actual = BaselineSemanticDigest.Compute(cache);
        Assert.Equal(expected, actual);

        // Second call hits the type-invoker cache and must produce the identical digest.
        Assert.Equal(expected, BaselineSemanticDigest.Compute(cache));
    }

    private static string ComputeReference(LcmCache cache)
    {
        var methods = typeof(LexEntrySnapshotter).Assembly
            .GetTypes()
            .Where(type => type.IsClass && type.IsAbstract && type.IsSealed &&
                type.Namespace == typeof(LexEntrySnapshotter).Namespace)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.Name == "Snapshot" && method.ReturnType == typeof(ObjectSnapshot))
            .Where(method =>
            {
                var parameters = method.GetParameters();
                return parameters.Length == 2 && parameters[0].ParameterType == typeof(LcmCache);
            })
            .OrderBy(method => method.DeclaringType!.FullName, StringComparer.Ordinal)
            .ToArray();

        using var sha = SHA256.Create();
        using var pass = SnapshotPass.Begin(cache);
        using (var crypto = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
        {
            crypto.WriteByte((byte)'{');
            var issueNumberField = MotifIssueSchema.TryResolveNumberField(cache);
            var guideLists = GdrSectionSupport.AllGuideLists(cache).Select(list => list.Guid).ToHashSet();
            var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances()
                .Where(value => !IsIssueData(cache, value, issueNumberField) &&
                    !IsGuideProse(value, guideLists) &&
                    methods.Any(method => method.GetParameters()[1].ParameterType.IsInstanceOfType(value)))
                .OrderBy(value => CanonicalId.FromGuid(value.Guid).Value, StringComparer.Ordinal);
            var index = 0;
            foreach (var value in objects)
            {
                var canonicalId = CanonicalId.FromGuid(value.Guid);
                var fields = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
                foreach (var method in methods)
                {
                    if (!method.GetParameters()[1].ParameterType.IsInstanceOfType(value)) continue;
                    var part = (ObjectSnapshot)method.Invoke(null, new object[] { cache, value })!;
                    foreach (var field in part.AlternativesFields)
                    {
                        if (field.Key == SnapshotFields.LexEntryBibliography) continue;
                        fields.Add(field.Key, field.Value);
                    }
                }
                index++;
                if (index > 1) crypto.WriteByte((byte)',');
                var fragment = CanonicalJson.CanonicalizeToUtf8(
                    ObjectSnapshotJsonWriter.WriteJson(new[] { new ObjectSnapshot(canonicalId, fields) }));
                crypto.Write(fragment, 1, fragment.Length - 2);
            }
            crypto.WriteByte((byte)'}');
        }

        var modelDigest = "sha256:" + Convert.ToHexStringLower(sha.Hash!);
        var judgmentSnapshot = HumanJudgmentReader.Read(cache);
        if (judgmentSnapshot.Judgments.Count == 0 && judgmentSnapshot.Unavailable.Count == 0)
            return modelDigest;
        var judgmentDigest = JudgmentLineageResolver.Resolve(judgmentSnapshot).Digest;
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes("motif-baseline-semantic-v2\0" + modelDigest + "\0" + judgmentDigest)));
    }

    private static bool IsIssueData(LcmCache cache, ICmObject value, int? numberField)
    {
        if (value.Guid == MotifIssueSchema.RecordTypeGuid) return true;
        if (value is ICmPossibilityList list && list == cache.LangProject.ResearchNotebookOA?.RecTypesOA &&
            list.Abbreviation.StringCount == 0 &&
            list.PossibilitiesOS.All(item => item.Guid == MotifIssueSchema.RecordTypeGuid))
            return true;
        for (var current = value; current is not null; current = current.Owner)
            if (current is IRnGenericRec record && MotifIssueSchema.IsIssueRecord(cache, record, numberField))
                return true;
        return false;
    }

    private static bool IsGuideProse(ICmObject value, HashSet<Guid> guideLists)
    {
        if (guideLists.Count == 0) return false;
        for (var current = value; current is not null; current = current.Owner)
        {
            if (current is ICmPossibility possibility && GdrSectionSupport.IsGuideData(possibility))
                return false;
            if (current is ICmPossibilityList list && guideLists.Contains(list.Guid))
                return true;
        }
        return false;
    }
}
