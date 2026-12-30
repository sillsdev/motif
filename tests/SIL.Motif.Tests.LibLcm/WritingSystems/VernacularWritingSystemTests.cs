using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Commands;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.LCModel.Core.WritingSystems;
using SIL.WritingSystems;
using SIL.Motif.Tests.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>A Proposal can add a vernacular writing system and make a current one the default (ADR 0014).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class VernacularWritingSystemTests(PristineProjectFixture pristine) : IDisposable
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
        var root = MachineScope.Scratch("SIL.Motif.Tests.VernWs", Guid.NewGuid().ToString("N"));
        _roots.Add(root);
        return root;
    }

    [Fact]
    public void BothOperationsSurviveSavingAndReopeningTheProject()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var original = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        Apply(cache, AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));
        Apply(cache, SetDefaultVernacularComposer.Build(cache, new("ta-Latn")));
        new FwDataProjectLoader().Save(cache);

        Assert.True(File.Exists(Path.Combine(
            Path.GetDirectoryName(cache.ProjectId.Path)!, "WritingSystemStore", "ta-Latn.ldml")));
        using var reopened = new ScratchCacheFactory().CreateFromFileCopy(cache.ProjectId.Path, NewRoot());
        var systems = reopened.ServiceLocator.WritingSystems;
        Assert.Equal("ta-Latn", systems.DefaultVernacularWritingSystem.Id);
        Assert.Equal(["ta-Latn", original], systems.CurrentVernacularWritingSystems.Select(ws => ws.Id).Take(2));
        Assert.Contains(systems.VernacularWritingSystems, ws => ws.Id == "ta-Latn");
        Assert.Equal("Tamil (phonemic)", systems.VernacularWritingSystems.Single(ws => ws.Id == "ta-Latn").Language.Name);
    }

    [Fact]
    public void ATagIsCanonicalisedSoTheReceiptAndLaterStepsAgree()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var add = Propose(AddVernacularWritingSystemComposer.Build(cache, new("ta-latn", null)));
        var run = ScratchDryRun.Of(cache, add);
        var effect = Assert.Single(run.ExpectedEffects);
        Assert.Equal("ta-Latn", Assert.Single(effect.After).Key);
        Assert.StartsWith("current@", effect.After["ta-Latn"], StringComparison.Ordinal);
        ProposalApplier.Apply(cache, add, run.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Apply(cache, SetDefaultVernacularComposer.Build(cache, new("ta-latn")));
        Assert.Equal("ta-Latn", cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id);
    }

    [Fact]
    public void ANameForAWritingSystemThatExistsIsRefusedAndNeverRenames()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        Apply(cache, AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));

        var rename = Propose(AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Something else")));
        var failure = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, rename));
        Assert.Contains("already exists", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal("Tamil (phonemic)", cache.ServiceLocator.WritingSystemManager.Get("ta-Latn").Language.Name);

        var same = Propose(AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));
        ScratchDryRun.Of(cache, same);
    }

    private static void Apply(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Propose(operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    [Fact]
    public void AddingAWritingSystemListsItLastAndSettingItDefaultMovesItFirst()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var original = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;

        var add = Propose(AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));
        var addRun = ScratchDryRun.Of(cache, add);
        var effect = Assert.Single(addRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.LangProjectWritingSystemVernacular, effect.Field);
        Assert.Equal("absent", effect.Before["ta-Latn"]);
        ProposalApplier.Apply(cache, add, addRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var current = () => cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Select(ws => ws.Id).ToList();
        Assert.Equal(original, current()[0]);
        Assert.Equal("ta-Latn", current()[^1]);

        var make = Propose(SetDefaultVernacularComposer.Build(cache, new("ta-Latn")));
        var makeRun = ScratchDryRun.Of(cache, make);
        Assert.Equal(original, makeRun.ExpectedEffects.Single().Before["default"]);
        ProposalApplier.Apply(cache, make, makeRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal("ta-Latn", current()[0]);
        Assert.Equal("ta-Latn", cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id);
        Assert.Contains(original, current());
    }

    [Fact]
    public void AnUnlistedWritingSystemCannotBeMadeTheDefault()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var proposal = Propose(SetDefaultVernacularComposer.Build(cache, new("zz-Latn")));
        var failure = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, proposal));
        Assert.Contains("add it first", failure.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ta Latn")]
    public void ABlankOrSpacedTagIsRefused(string tag) =>
        Assert.ThrowsAny<Exception>(() => VernacularWritingSystemIntentParser.ParseAdd(
            System.Text.Json.JsonSerializer.SerializeToElement(new { ws = tag })));

    [Fact]
    public void ChangingTheDefaultVernacularChangesTheBaselineDigestSoBeforeReuseMisses()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        Apply(cache, AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, SetDefaultVernacularComposer.Build(cache, new("ta-Latn")));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ChangingParserParametersChangesTheBaselineDigestSoBeforeReuseMisses()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.MorphologicalDataOA.ParserParameters = "<ParserParameters><HC><NoDefaultCompounding>true</NoDefaultCompounding></HC></ParserParameters>");
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void AnUnrelatedChangeKeepsTheBaselineDigestSoBeforeReuseStillHits()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.DateCreated = cache.LangProject.DateCreated.AddDays(-1));
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
    }

    private static void EditDefaultVernacularSet(LcmCache cache, string set, Action<CharacterSetDefinition> edit)
    {
        var ws = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
        if (!ws.CharacterSets.TryGet(set, out var found))
        {
            found = new CharacterSetDefinition(set);
            ws.CharacterSets.Add(found);
        }
        edit(found);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("punctuation")]
    public void EditingTheDefaultVernacularExemplarCharactersChangesTheBaselineDigest(string set)
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        EditDefaultVernacularSet(cache, set, found => found.Characters.Add("\u01B6"));
        var added = BaselineSemanticDigest.Compute(cache);
        Assert.NotEqual(before, added);
        EditDefaultVernacularSet(cache, set, found => found.Characters.Remove("\u01B6"));
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ExemplarCharactersAreNormalisedSoTheirFormAndOrderDoNotMoveTheDigest()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        EditDefaultVernacularSet(cache, "main", found => { found.Characters.Add("\u00E9"); found.Characters.Add("\u01B6"); });
        var composed = BaselineSemanticDigest.Compute(cache);
        EditDefaultVernacularSet(cache, "main", found =>
        {
            found.Characters.Clear();
            found.Characters.Add("\u01B6");
            found.Characters.Add("e\u0301");
        });
        Assert.Equal(composed, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ListingAnotherVernacularWritingSystemChangesTheBaselineDigestWithoutChangingTheDefault()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ASetAffixMaxAppsProposalMovesTheBaselineDigest()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var category = CanonicalId.FromGuid(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Guid);
        var msa = AffixTestSupport.AddInflectionalPrefix(cache, "mi", category).Msa;
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, SetAffixMaxAppsComposer.Build(cache, new(msa, 1, 2)));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ASetMaxRootsProposalMovesTheBaselineDigest()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, SetMaxRootsComposer.Build(cache, new(3)));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void AMaxAppsEditOfACompoundRuleMovesTheBaselineDigest()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var noun = CanonicalId.FromGuid(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Guid);
        Apply(cache, AuthorCompoundRuleComposer.Build(cache,
            new(SIL.Motif.Runner.Operations.CompoundRulePayload.Endocentric, null, noun, noun, true, null)));
        var rule = cache.LangProject.MorphologicalDataOA.CompoundRulesOS[0];
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, EditCompoundRuleComposer.Build(cache,
            new(CanonicalId.FromGuid(rule.Guid), null, null, MaxApps: 2)));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ASetDefaultVernacularProposalMovesTheBaselineDigest()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        Apply(cache, AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", "Tamil (phonemic)")));
        var before = BaselineSemanticDigest.Compute(cache);
        Apply(cache, SetDefaultVernacularComposer.Build(cache, new("ta-Latn")));
        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    private (string Project, string Digest, string[] Main) SaveProjectWithExemplars()
    {
        var project = pristine.CopyProjectFile();
        using var liveLease = ProjectApplyLease.TryAcquire(project)!;
        using var live = new FwDataProjectLoader().LoadCacheForWrite(project, liveLease);
        EditDefaultVernacularSet(live, "main", found => { found.Characters.Add("\u01B6"); found.Characters.Add("\u00E9"); });
        new FwDataProjectLoader().Save(live);
        var ldml = Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore"), "*.ldml")
            .Select(File.ReadAllText).ToArray();
        Assert.Contains(ldml, text => text.Contains("\\u01B6", StringComparison.Ordinal));
        var main = MainCharacters(live);
        Assert.NotEmpty(main);
        return (project, BaselineSemanticDigest.Compute(live), main);
    }

    [Fact]
    public void ARetainedTrialSourceFolderGivesTheSameExemplarsAndDigestAsTheProject()
    {
        var (project, liveDigest, liveMain) = SaveProjectWithExemplars();
        var retained = AssessmentSourceFolders.Publish(NewRoot(), project);
        Assert.True(Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(retained)!, "WritingSystemStore"), "*.ldml").Any());

        using var scratch = AssessmentSourceScratch.Create(retained, BatchInvocationEvidence.DigestSource(retained));
        using var copy = new FwDataProjectLoader().LoadPrivateCache(scratch.Path);
        Assert.Equal(liveMain, MainCharacters(copy));
        Assert.Equal(liveDigest, BaselineSemanticDigest.Compute(copy));
    }

    [Fact]
    public void TwoSourcesWithTheSameFwDataAndDifferentLdmlGetDifferentIdentitiesAndFolders()
    {
        var (project, _, _) = SaveProjectWithExemplars();
        var other = pristine.CopyProjectFile();
        File.Copy(project, other, overwrite: true);
        var store = Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore");
        var otherStore = Path.Combine(Path.GetDirectoryName(other)!, "WritingSystemStore");
        Directory.CreateDirectory(otherStore);
        foreach (var file in Directory.EnumerateFiles(store, "*.ldml")) File.Copy(file, Path.Combine(otherStore, Path.GetFileName(file)), true);
        Assert.Equal(BatchInvocationEvidence.DigestSource(project), BatchInvocationEvidence.DigestSource(other));

        var edited = Directory.EnumerateFiles(otherStore, "*.ldml").Order().First(file => File.ReadAllText(file).Contains("\\u01B6", StringComparison.Ordinal));
        File.WriteAllText(edited, File.ReadAllText(edited).Replace("\\u01B6", "\\u01B7", StringComparison.Ordinal));

        Assert.Equal(BatchInvocationEvidence.DigestFile(project), BatchInvocationEvidence.DigestFile(other));
        Assert.NotEqual(BatchInvocationEvidence.DigestSource(project), BatchInvocationEvidence.DigestSource(other));
        var root = NewRoot();
        Assert.NotEqual(AssessmentSourceFolders.Publish(root, project), AssessmentSourceFolders.Publish(root, other));
    }

    private static string[] MainCharacters(LcmCache cache) =>
        cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.CharacterSets.TryGet("main", out var main)
            ? main.Characters.OrderBy(c => c, StringComparer.Ordinal).ToArray() : [];

    private static Proposal Propose(IReadOnlyList<OperationEnvelope> operations) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
}
