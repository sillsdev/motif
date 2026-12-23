using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.LiveHost.HumanJudgments;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Host;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class BaselineBundleTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.BaselineBundleTests", Guid.NewGuid().ToString("N"));
    private readonly LcmCache _cache;
    private readonly FwDataProjectLoader _loader = new();
    private readonly SeededProject _seed;

    public BaselineBundleTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        _cache = pristine.NewScratch();
        _seed = pristine.Seed;

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var vernacular = _cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
            vernacular.DefaultCollation = new IcuRulesCollationDefinition("standard") { IcuRules = "&z < a" };
            vernacular.CharacterSets.Clear();
            vernacular.CharacterSets.Add(new CharacterSetDefinition("main") { Characters = { "a", "z", "'" } });
        });

        _cache.ServiceLocator.WritingSystemManager.Save();
        _loader.Save(_cache);
    }

    [Fact]
    public async Task ACapturedCopyReloadsWithEquivalentModelAndWritingSystems()
    {
        var copy = await new SavedProjectFileCopier().CopyAsync(
            _cache.ProjectId.Path, Path.Combine(_root, "captured"), CancellationToken.None);

        using var scratch = _loader.LoadPrivateCache(copy.FwDataPath);
        Assert.Equal(BaselineSemanticDigest.Compute(_cache), BaselineSemanticDigest.Compute(scratch));
        Assert.Equal(ModelIdentitySet(_cache), ModelIdentitySet(scratch));
        var expected = _cache.ServiceLocator.WritingSystems.AllWritingSystems.OrderBy(ws => ws.LanguageTag).ToArray();
        var actual = scratch.ServiceLocator.WritingSystems.AllWritingSystems.OrderBy(ws => ws.LanguageTag).ToArray();
        Assert.Equal(expected.Select(ws => ws.LanguageTag), actual.Select(ws => ws.LanguageTag));
        var vernacular = scratch.ServiceLocator.WritingSystemManager.Get(NewLangProjFixture.VernacularTag);
        Assert.Equal("&z < a", Assert.IsType<IcuRulesCollationDefinition>(vernacular.DefaultCollation).IcuRules);
        Assert.Equal(
            new[] { "'", "a", "z" },
            vernacular.CharacterSets.Single().Characters.OrderBy(character => character, StringComparer.Ordinal));
    }

    [Fact]
    public void SemanticDigestWithoutJudgmentsMatchesTheCanonicalModelAggregate()
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
            entry.CitationForm.set_String(_cache.DefaultVernWs, "control\u000fcharacter");
        });

        var snapshots = ProjectSnapshots(_cache);
        var expectedJson = ObjectSnapshotJsonWriter.WriteJson(snapshots);
        var expectedCanonical = CanonicalJson.CanonicalizeToUtf8(expectedJson);
        var modelDigest = Digest(expectedCanonical);
        Assert.Equal(modelDigest, BaselineSemanticDigest.Compute(_cache));
    }

    [Fact]
    public void SemanticDigestChangesWhenAProjectJudgmentIsAddedOrItsReasonChanges()
    {
        var before = BaselineSemanticDigest.Compute(_cache);
        var fieldId = NotebookJudgmentFixture.InitializeReservedField(_cache);
        Assert.Equal(before, BaselineSemanticDigest.Compute(_cache));
        var recordGuid = Guid.NewGuid();
        var projectId = CanonicalId.FromGuid(_cache.LangProject.Guid).Value;
        var judgment = new HumanJudgment(projectId, CanonicalId.FromGuid(Guid.NewGuid()).Value,
            CanonicalId.FromGuid(recordGuid).Value, [], new DispositionJudgment(
                new ProjectJudgmentSubject(projectId), "P-test", ParsimonyDispositionKind.Keep,
                "sha256:" + new string('1', 64), "contract-v1", "sample subject", "Sample measure"));
        var record = NotebookJudgmentFixture.AddRecord(_cache, recordGuid, fieldId,
            HumanJudgmentCodec.Format(judgment));
        var afterAdd = BaselineSemanticDigest.Compute(_cache);

        NotebookJudgmentFixture.SetParagraphs(_cache, record,
            HumanJudgmentCodec.Format(judgment).Statement, "reviewed");

        Assert.NotEqual(before, afterAdd);
        Assert.NotEqual(afterAdd, BaselineSemanticDigest.Compute(_cache));
    }

    [Fact]
    public void SemanticDigest_ObservesCancellationDuringProjection()
    {
        using var cancellation = new CancellationTokenSource();
        var projected = 0;

        Assert.ThrowsAny<OperationCanceledException>(() => BaselineSemanticDigest.Compute(
            _cache,
            cancellation.Token,
            _ =>
            {
                if (++projected == 2) cancellation.Cancel();
            }));
        Assert.Equal(2, projected);
    }

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(_root, true);
    }

    private static string Digest(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return "sha256:" + string.Concat(sha.ComputeHash(bytes).Select(value => value.ToString("x2")));
    }

    private static IReadOnlyList<ObjectSnapshot> ProjectSnapshots(LcmCache cache)
    {
        var methods = typeof(LexEntrySnapshotter).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.Name == "Snapshot" && method.ReturnType == typeof(ObjectSnapshot))
            .Where(method => method.GetParameters() is { Length: 2 } parameters &&
                parameters[0].ParameterType == typeof(LcmCache))
            .ToArray();
        var snapshots = new List<ObjectSnapshot>();
        foreach (var value in cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances())
        {
            var fields = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
            var applicable = methods.Where(candidate =>
                candidate.GetParameters()[1].ParameterType.IsInstanceOfType(value)).ToArray();
            foreach (var method in applicable)
            {
                var part = (ObjectSnapshot)method.Invoke(null, new object[] { cache, value })!;
                foreach (var field in part.AlternativesFields) fields.Add(field.Key, field.Value);
            }
            if (applicable.Length > 0)
                snapshots.Add(new ObjectSnapshot(CanonicalId.FromGuid(value.Guid), fields));
        }
        return snapshots.OrderBy(snapshot => snapshot.CanonicalId.Value, StringComparer.Ordinal).ToArray();
    }

    private static string[] ModelIdentitySet(LcmCache cache) =>
        cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances()
            .Select(value => CanonicalId.FromGuid(value.Guid).Value + ":" + value.ClassID)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
}
