using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>A second meaning goes onto the entry under an analysis it has, and the refusals name the next command.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AddSenseComposerTests : IClassFixture<AddSenseComposerTests.SharedCache>
{
    /// <summary>One initialized project cache with Particle added once and reset in memory between tests.</summary>
    public sealed class SharedCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialPos;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialWordforms;
        private readonly HashSet<Guid> _initialResources;

        internal CanonicalId VerbId { get; }
        internal CanonicalId ParticleId { get; }

        public SharedCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                VerbId = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
                ParticleId = AddCategory(_cache, "Particle");
                _initialPos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                    .Select(item => item.Guid).ToHashSet();
                _initialEntries = _cache.LangProject.LexDbOA.Entries
                    .Select(item => item.Guid).ToHashSet();
                _initialWordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (LcmCache Cache, CanonicalId Stem, CanonicalId VerbMsa) AcquireClean()
        {
            Reset();
            var (stem, verbMsa, _) = AddStemDirect(_cache, "mao", VerbId);
            return (_cache, stem, verbMsa);
        }

        private void Reset()
        {
            var wordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Where(item => !_initialWordforms.Contains(item.Guid)).ToArray();
            var entries = _cache.LangProject.LexDbOA.Entries
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var extraPos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                .Where(item => !_initialPos.Contains(item.Guid)).ToArray();
            var extraResources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (wordforms.Length == 0 && entries.Length == 0 &&
                extraPos.Length == 0 && extraResources.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in wordforms)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraPos)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraResources)
                    if (item.IsValidObject) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private readonly LcmCache _cache;
    private readonly CanonicalId _verb;
    private readonly CanonicalId _particle;
    private readonly CanonicalId _stem;
    private readonly CanonicalId _verbMsa;

    public AddSenseComposerTests(SharedCache shared)
    {
        (_cache, _stem, _verbMsa) = shared.AcquireClean();
        _verb = shared.VerbId;
        _particle = shared.ParticleId;
    }

    // Execute composer operations directly in memory except on the representative dry-run/apply checks.
    private static Proposal ApplyDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return Proposal(operations);
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddStemDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    [Fact]
    public void ASecondSenseSharesTheEntrysOnlyAnalysisWithoutAHomograph()
    {
        var entry = Get<ILexEntry>(_cache, _stem);
        var entriesBefore = _cache.LangProject.LexDbOA.Entries.Count();
        ApplyOps(_cache, AddSenseComposer.Build(_cache,
            new(_stem, "be extinguished", Anal(_cache), "go out, of fire")));

        Assert.Equal(entriesBefore, _cache.LangProject.LexDbOA.Entries.Count());
        Assert.Equal(2, entry.SensesOS.Count);
        Assert.Single(entry.MorphoSyntaxAnalysesOC);
        var added = entry.SensesOS[1];
        Assert.Equal("be extinguished", added.Gloss.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal("go out, of fire", added.Definition.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal(_verbMsa.ToGuid(), added.MorphoSyntaxAnalysisRA.Guid);
    }

    [Fact]
    public void AnEntryWithSeveralAnalysesRefusesAndGivesTheIntentToRunWithEachAnalysisId()
    {
        var second = Created(ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_stem,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _particle), Gloss: "so", AnalysisWritingSystem: Anal(_cache)))),
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create);

        var refused = Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(_stem, "thus", Anal(_cache))));
        Assert.Contains("has 2 analyses", refused.Message, StringComparison.Ordinal);
        Assert.Contains(_verbMsa.Value, refused.Message, StringComparison.Ordinal);
        Assert.Contains(second.Value, refused.Message, StringComparison.Ordinal);
        Assert.Contains("(stem, Particle)", refused.Message, StringComparison.Ordinal);
        JsonAssert.HasMember(JsonAssert.ParseAfter(refused.Message, "compose-add-sense with "), "entry", _stem.Value);

        ApplyDirect(_cache, AddSenseComposer.Build(_cache, new(_stem, "thus", Anal(_cache), Analysis: second)));
        Assert.Equal(second.ToGuid(), Get<ILexEntry>(_cache, _stem).SensesOS.Last().MorphoSyntaxAnalysisRA.Guid);
    }

    [Fact]
    public void AForeignAnalysisASameAnalysisDuplicateGlossAndAnUnknownWritingSystemAreRefusedWithTheNextStep()
    {
        var other = AddStemDirect(_cache, "kaun", _verb);
        var foreign = Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(_stem, "x", Anal(_cache), Analysis: other.Msa)));
        Assert.Contains("is not an analysis of entry", foreign.Message, StringComparison.Ordinal);
        Assert.Contains(_verbMsa.Value, foreign.Message, StringComparison.Ordinal);
        Assert.Contains("compose-add-morphosyntax-analysis", foreign.Message, StringComparison.Ordinal);

        var duplicate = Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(_stem, "mao", Anal(_cache))));
        Assert.Contains("already has a sense glossed 'mao' under that analysis", duplicate.Message, StringComparison.Ordinal);
        Assert.Contains("compose-edit-gloss", duplicate.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(_stem, "x", "zz-Latn-x-nowhere")));
        Assert.Throws<InvalidOperationException>(() => AddSenseComposer.Build(_cache,
            new(CanonicalId.Mint(), "x", Anal(_cache))));
    }

    [Fact]
    public void ASameGlossUnderAnotherAnalysisIsAllowedAndUnderTheSameOneIsRefused()
    {
        var particle = Created(ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_stem,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _particle), Gloss: "so", AnalysisWritingSystem: Anal(_cache)))),
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create);

        Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(_stem, "mao", Anal(_cache), Analysis: _verbMsa)));
        ApplyDirect(_cache, AddSenseComposer.Build(_cache, new(_stem, "mao", Anal(_cache), Analysis: particle)));

        var entry = Get<ILexEntry>(_cache, _stem);
        Assert.Equal(particle.ToGuid(), entry.SensesOS.Last().MorphoSyntaxAnalysisRA.Guid);
        Assert.Equal("mao", entry.SensesOS.Last().Gloss.get_String(_cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void TheIntentIsClosedAndNeedsEntryGlossAndWritingSystem()
    {
        var missing = JsonSerializer.SerializeToElement(new { entry = _stem.Value, gloss = "x" });
        Assert.ThrowsAny<Exception>(() => AddSenseIntentParser.Parse(missing));
        var extra = JsonSerializer.SerializeToElement(new { entry = _stem.Value, gloss = "x", analysisWs = "en", msa = 1 });
        Assert.Throws<ContractParseException>(() => AddSenseIntentParser.Parse(extra));
    }

    [Fact]
    public void ASenseCanBePointedAtAnotherAnalysisOfItsEntryAndTheOrphanedAnalysisIsNamedInTheRationale()
    {
        var particle = Created(ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_stem,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _particle), Gloss: "so", AnalysisWritingSystem: Anal(_cache)))),
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var entry = Get<ILexEntry>(_cache, _stem);
        var original = Id(entry.SensesOS[0]);

        var operations = SetSenseMsaComposer.Build(_cache, new(original, particle));
        Assert.Contains("LibLCM removes that analysis", Assert.Single(operations).Rationale, StringComparison.Ordinal);
        ApplyOps(_cache, operations);

        Assert.All(entry.SensesOS, sense => Assert.Equal(particle.ToGuid(), sense.MorphoSyntaxAnalysisRA.Guid));
        Assert.Single(entry.MorphoSyntaxAnalysesOC);
        Assert.Equal("mao", entry.SensesOS[0].Gloss.get_String(_cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void ARepointingRefusesForeignAnalysesSameAnalysisAndNonSensesAndNamesTheNextCommand()
    {
        var other = AddStemDirect(_cache, "kaun", _verb);
        var sense = Id(Get<ILexEntry>(_cache, _stem).SensesOS[0]);

        var foreign = Assert.Throws<InvalidOperationException>(() =>
            SetSenseMsaComposer.Build(_cache, new(sense, other.Msa)));
        Assert.Contains("is not an analysis of the sense's entry", foreign.Message, StringComparison.Ordinal);
        Assert.Contains(_verbMsa.Value, foreign.Message, StringComparison.Ordinal);
        var retry = JsonAssert.ParseAfter(foreign.Message, "compose-add-morphosyntax-analysis with ");
        JsonAssert.HasMember(retry, "entry", _stem.Value);
        JsonAssert.HasMember(retry, "senses", new System.Text.Json.Nodes.JsonArray(sense.Value));

        var same = Assert.Throws<InvalidOperationException>(() =>
            SetSenseMsaComposer.Build(_cache, new(sense, _verbMsa)));
        Assert.Contains("already uses analysis", same.Message, StringComparison.Ordinal);

        var notASense = Assert.Throws<InvalidOperationException>(() =>
            SetSenseMsaComposer.Build(_cache, new(_stem, _verbMsa)));
        Assert.Contains("'sense' must name a sense", notASense.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthoringTheSameEntryTwiceGivesTheSameOperationsAndDigest()
    {
        var intent = new AuthorLexicalEntryIntent("ig", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), "not",
            Anal(_cache), new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb));
        IReadOnlyList<OperationEnvelope> first, second;
        using (DerivedIdScope.Begin("one compose step")) first = AuthorLexicalEntryComposer.Build(_cache, intent);
        using (DerivedIdScope.Begin("one compose step")) second = AuthorLexicalEntryComposer.Build(_cache, intent);

        Assert.Equal(first.Select(op => op.OperationId), second.Select(op => op.OperationId));
        Assert.Equal(first.Select(op => op.EntityId), second.Select(op => op.EntityId));
        Assert.Equal(DigestOf(first), DigestOf(second));
    }

    private static string DigestOf(IReadOnlyList<OperationEnvelope> operations) =>
        SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(new Proposal(
            new Dictionary<string, string> { ["analysis"] = "1.0" }, CanonicalId.FromGuid(Guid.Empty), null, operations));

    [Fact]
    public void ARepointingKeepsAnAffixSenseOnAnAffixAnalysis()
    {
        var suffix = ApplyDirect(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("ig",
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), "not", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb))));
        var entryId = Created(suffix, LexDbEntriesOperationKinds.Create);
        var second = Created(ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache, new(entryId,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _particle), Gloss: "no", AnalysisWritingSystem: Anal(_cache)))),
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var entry = Get<ILexEntry>(_cache, entryId);

        ApplyDirect(_cache, SetSenseMsaComposer.Build(_cache, new(Id(entry.SensesOS[0]), second)));
        Assert.Equal(second.ToGuid(), entry.SensesOS[0].MorphoSyntaxAnalysisRA.Guid);
    }

    [Fact]
    public void ARepointingRefusesAnAffixAnalysisForAStemSenseAndAStemAnalysisForAnAffixSense()
    {
        var suffix = ApplyDirect(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("ig",
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), "not", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb))));
        var affix = Get<ILexEntry>(_cache, Created(suffix, LexDbEntriesOperationKinds.Create));
        var stem = Get<ILexEntry>(_cache, _stem);
        IMoInflAffMsa affixOnStem = null!;
        IMoStemMsa stemOnAffix = null!;
        UndoableUnitOfWorkHelper.Do("undo", "redo", _cache.ServiceLocator.GetInstance<IActionHandler>(), () =>
        {
            affixOnStem = _cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            stem.MorphoSyntaxAnalysesOC.Add(affixOnStem);
            stemOnAffix = _cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            affix.MorphoSyntaxAnalysesOC.Add(stemOnAffix);
        });

        var toAffix = Assert.Throws<InvalidOperationException>(() =>
            SetSenseMsaComposer.Build(_cache, new(Id(stem.SensesOS[0]), Id(affixOnStem))));
        Assert.Contains("a stem form", toAffix.Message, StringComparison.Ordinal);
        var toStem = Assert.Throws<InvalidOperationException>(() =>
            SetSenseMsaComposer.Build(_cache, new(Id(affix.SensesOS[0]), Id(stemOnAffix))));
        Assert.Contains("an affix form", toStem.Message, StringComparison.Ordinal);

        UndoableUnitOfWorkHelper.Do("undo", "redo", _cache.ServiceLocator.GetInstance<IActionHandler>(), () => stem.LexemeFormOA = null);
        var noForm = Assert.Throws<InvalidOperationException>(() =>
            SetSenseMsaComposer.Build(_cache, new(Id(stem.SensesOS[0]), Id(affixOnStem))));
        Assert.Contains("has no lexeme form", noForm.Message, StringComparison.Ordinal);
    }
}
