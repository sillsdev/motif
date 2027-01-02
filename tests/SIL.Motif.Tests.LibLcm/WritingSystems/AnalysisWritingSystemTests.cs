using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>A Proposal can add an analysis writing system and author glosses in it without touching vernacular ones (ADR 0014).</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class AnalysisWritingSystemTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly List<LcmCache> _caches = [];
    private readonly List<string> _roots = [];

    public void Dispose()
    {
        foreach (var cache in _caches.Where(cache => !cache.IsDisposed)) cache.Dispose();
        foreach (var root in _roots.Where(Directory.Exists)) Directory.Delete(root, recursive: true);
    }

    private string NewRoot()
    {
        var root = MachineScope.Scratch("SIL.Motif.Tests.AnalWs", Guid.NewGuid().ToString("N"));
        _roots.Add(root);
        return root;
    }

    [Theory]
    [InlineData("fr", "French")]
    [InlineData("en-x-uniq", "Unique glosses")]
    public void AddingAnAnalysisWritingSystemPersistsAndLeavesVernacularAndDefaultAnalysisAlone(string tag, string name)
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var originalDefaultAnalysis = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;
        var originalVernacular = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Select(ws => ws.Id).ToArray();
        var originalAllVernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Id).ToArray();

        var add = Propose(AddAnalysisWritingSystemComposer.Build(cache, new(tag, name)));
        var run = ScratchDryRun.Of(cache, add);
        var effect = Assert.Single(run.ExpectedEffects);
        Assert.Equal(SnapshotFields.LangProjectWritingSystemAnalysis, effect.Field);
        Assert.Equal("absent", effect.Before[tag]);
        Assert.StartsWith("current@", effect.After[tag], StringComparison.Ordinal);
        ProposalApplier.Apply(cache, add, run.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        new FwDataProjectLoader().Save(cache);

        Assert.True(File.Exists(Path.Combine(
            Path.GetDirectoryName(cache.ProjectId.Path)!, "WritingSystemStore", tag + ".ldml")));
        using var reopened = new ScratchCacheFactory().CreateFromFileCopy(cache.ProjectId.Path, NewRoot());
        var systems = reopened.ServiceLocator.WritingSystems;
        Assert.Equal(originalDefaultAnalysis, systems.DefaultAnalysisWritingSystem.Id);
        Assert.Equal(tag, systems.CurrentAnalysisWritingSystems[^1].Id);
        Assert.Contains(systems.AnalysisWritingSystems, ws => ws.Id == tag);
        Assert.Equal(name, systems.AnalysisWritingSystems.Single(ws => ws.Id == tag).Language.Name);
        Assert.Equal(originalVernacular, systems.CurrentVernacularWritingSystems.Select(ws => ws.Id).ToArray());
        Assert.Equal(originalAllVernacular, systems.VernacularWritingSystems.Select(ws => ws.Id).ToArray());
    }

    [Fact]
    public void GlossAuthoredInAnAddedAnalysisWritingSystemPersistsBesideTheDefaultGloss()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        const string uniqueWs = "en-x-uniq";
        var senseId = CanonicalId.FromGuid(pristine.Seed.FirstSenseId);
        var defaultWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var originalGloss = cache.ServiceLocator.GetInstance<ILexSenseRepository>()
            .GetObject(pristine.Seed.FirstSenseId).Gloss.get_String(cache.DefaultAnalWs).Text;

        Apply(cache, AddAnalysisWritingSystemComposer.Build(cache, new(uniqueWs, "Unique glosses")));
        var editGloss = EditLexicalTextComposer.Build(cache,
            new(senseId, [new(uniqueWs, "", originalGloss + ".UNIQUE")]), "gloss");
        Apply(cache, editGloss);
        new FwDataProjectLoader().Save(cache);

        using var reopened = new ScratchCacheFactory().CreateFromFileCopy(cache.ProjectId.Path, NewRoot());
        var sense = reopened.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId);
        var defaultHandle = reopened.WritingSystemFactory.GetWsFromStr(defaultWs);
        var uniqueHandle = reopened.WritingSystemFactory.GetWsFromStr(uniqueWs);
        Assert.True(uniqueHandle != 0);
        Assert.Equal(originalGloss, sense.Gloss.get_String(defaultHandle).Text);
        Assert.Equal(originalGloss + ".UNIQUE", sense.Gloss.get_String(uniqueHandle).Text);
    }

    [Fact]
    public void AddSenseAcceptsAnAddedAnalysisWritingSystemWithoutChangingTheDefaultGloss()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        const string addedWs = "id";
        var entryId = CanonicalId.FromGuid(pristine.Seed.FirstEntryId);
        var originalDefaultGloss = cache.ServiceLocator.GetInstance<ILexSenseRepository>()
            .GetObject(pristine.Seed.FirstSenseId).Gloss.get_String(cache.DefaultAnalWs).Text;

        Apply(cache, AddAnalysisWritingSystemComposer.Build(cache, new(addedWs, "Indonesian")));
        var addSense = AddSenseComposer.Build(cache, new(entryId, "arti baru", addedWs));
        Apply(cache, addSense);

        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var addedHandle = cache.WritingSystemFactory.GetWsFromStr(addedWs);
        Assert.Equal(originalDefaultGloss, cache.ServiceLocator.GetInstance<ILexSenseRepository>()
            .GetObject(pristine.Seed.FirstSenseId).Gloss.get_String(cache.DefaultAnalWs).Text);
        Assert.Contains(entry.AllSenses, sense => sense.Gloss.get_String(addedHandle).Text == "arti baru");
    }

    [Fact]
    public void ATagIsCanonicalisedSoTheEffectAndSlotKeyAgree()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var add = Propose(AddAnalysisWritingSystemComposer.Build(cache, new("fr-fr", null)));
        var run = ScratchDryRun.Of(cache, add);
        var effect = Assert.Single(run.ExpectedEffects);
        Assert.Equal("fr-FR", Assert.Single(effect.After).Key);
        Assert.StartsWith("current@", effect.After["fr-FR"], StringComparison.Ordinal);
        ProposalApplier.Apply(cache, add, run.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var canonical = cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Select(ws => ws.Id).ToArray();
        Assert.Contains("fr-FR", canonical);
    }

    [Fact]
    public void ANameForAnExistingAnalysisWritingSystemIsRefusedAndSameTagStaysInPlace()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        Apply(cache, AddAnalysisWritingSystemComposer.Build(cache, new("fr", "French")));
        var before = cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Select(ws => ws.Id).ToArray();

        var composeRename = Assert.Throws<InvalidOperationException>(() =>
            AddAnalysisWritingSystemComposer.Build(cache, new("fr", "Something else")));
        Assert.Contains("already exists", composeRename.Message, StringComparison.Ordinal);

        var directRename = Propose([new OperationEnvelope(CanonicalId.Mint(),
            LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis,
            target: CanonicalId.FromGuid(cache.LangProject.Guid),
            after: JsonSerializer.SerializeToElement(new { ws = "fr", name = "Something else" }))]);
        var dryRunFailure = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, directRename));
        Assert.Contains("already exists", dryRunFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal("French", cache.ServiceLocator.WritingSystemManager.Get("fr").Language.Name);

        Apply(cache, AddAnalysisWritingSystemComposer.Build(cache, new("fr", "French")));
        Assert.Equal(before, cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Select(ws => ws.Id).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("en uniq")]
    public void ABlankOrSpacedTagIsRefused(string tag) =>
        Assert.ThrowsAny<Exception>(() => AnalysisWritingSystemIntentParser.ParseAdd(
            JsonSerializer.SerializeToElement(new { ws = tag })));

    [Theory]
    [InlineData("en-")]
    [InlineData("not_a_tag")]
    public void AnInvalidLanguageTagIsRefusedAtComposeAndDryRun(string tag)
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);

        var composeFailure = Assert.Throws<InvalidOperationException>(() =>
            AddAnalysisWritingSystemComposer.Build(cache, new(tag, null)));
        Assert.Contains("not a valid language tag", composeFailure.Message, StringComparison.Ordinal);

        var direct = Propose([new OperationEnvelope(CanonicalId.Mint(),
            LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis,
            target: CanonicalId.FromGuid(cache.LangProject.Guid),
            after: JsonSerializer.SerializeToElement(new { ws = tag }))]);
        var dryRunFailure = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, direct));
        Assert.Contains("not a valid language tag", dryRunFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AddingAnAnalysisWritingSystemMovesTheBaselineDigest()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, AddAnalysisWritingSystemComposer.Build(cache, new("fr", "French")));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    private static void Apply(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Propose(operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests", "",
            SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    private static Proposal Propose(IReadOnlyList<OperationEnvelope> operations) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
}
