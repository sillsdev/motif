using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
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

/// <summary>An entry gains a second grammatical info, and its senses can point at either one.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class AddMorphoSyntaxAnalysisComposerTests : IClassFixture<AddMorphoSyntaxAnalysisComposerTests.SharedCache>
{
    /// <summary>One initialized project cache reset in memory between tests.</summary>
    public sealed class SharedCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly IPartOfSpeech _verb;
        private readonly IPartOfSpeech _copula;
        private readonly HashSet<Guid> _initialPos;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialVerbClasses;
        private readonly HashSet<Guid> _initialCopulaClasses;
        private readonly HashSet<Guid> _initialVerbSlots;
        private readonly HashSet<Guid> _initialProhibitions;
        private readonly HashSet<Guid> _initialWordforms;
        private readonly HashSet<Guid> _initialResources;

        internal CanonicalId VerbId { get; }
        internal CanonicalId CopulaId { get; }

        public SharedCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                VerbId = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
                CopulaId = AddCategory(_cache, "Copula");
                _verb = Get<IPartOfSpeech>(_cache, VerbId);
                _copula = Get<IPartOfSpeech>(_cache, CopulaId);
                _initialPos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                    .Select(item => item.Guid).ToHashSet();
                _initialEntries = _cache.LangProject.LexDbOA.Entries
                    .Select(item => item.Guid).ToHashSet();
                _initialVerbClasses = _verb.InflectionClassesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialCopulaClasses = _copula.InflectionClassesOC
                    .Select(item => item.Guid).ToHashSet();
                _initialVerbSlots = _verb.AffixSlotsOC
                    .Select(item => item.Guid).ToHashSet();
                _initialProhibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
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

        internal (LcmCache Cache, CanonicalId Suffix, CanonicalId FirstMsa) AcquireClean()
        {
            Reset();
            var created = ApplyDirect(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("ig",
                Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), "not", Anal(_cache),
                new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, VerbId))));
            return (_cache,
                Created(created, LexDbEntriesOperationKinds.Create),
                Created(created, LexEntryMorphoSyntaxAnalysesOperationKinds.Create));
        }

        private void Reset()
        {
            var prohibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                .Where(item => !_initialProhibitions.Contains(item.Guid)).ToArray();
            var wordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Where(item => !_initialWordforms.Contains(item.Guid)).ToArray();
            var entries = _cache.LangProject.LexDbOA.Entries
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var slots = _verb.AffixSlotsOC
                .Where(item => !_initialVerbSlots.Contains(item.Guid)).ToArray();
            var verbClasses = _verb.InflectionClassesOC
                .Where(item => !_initialVerbClasses.Contains(item.Guid)).ToArray();
            var copulaClasses = _copula.InflectionClassesOC
                .Where(item => !_initialCopulaClasses.Contains(item.Guid)).ToArray();
            var extraPos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                .Where(item => !_initialPos.Contains(item.Guid)).ToArray();
            var extraResources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (prohibitions.Length == 0 && wordforms.Length == 0 && entries.Length == 0 &&
                slots.Length == 0 && verbClasses.Length == 0 && copulaClasses.Length == 0 &&
                extraPos.Length == 0 && extraResources.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in prohibitions)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in wordforms)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in slots)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in verbClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in copulaClasses)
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
    private readonly CanonicalId _copula;
    private readonly CanonicalId _suffix;
    private readonly CanonicalId _firstMsa;

    public AddMorphoSyntaxAnalysisComposerTests(SharedCache shared)
    {
        (_cache, _suffix, _firstMsa) = shared.AcquireClean();
        _verb = shared.VerbId;
        _copula = shared.CopulaId;
    }

    // Execute composer operations directly in memory; none of these cases test dry-run or rollback.
    private static Proposal ApplyDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return Proposal(operations);
    }

    private static CanonicalId AddInflectionClassDirect(LcmCache cache, CanonicalId category, string name) =>
        Created(ApplyDirect(cache, AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);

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
    public void ASecondAnalysisKeepsTheFirstAndANewSenseOrAnExistingSenseCanPointAtIt()
    {
        var entry = Get<ILexEntry>(_cache, _suffix);
        var firstSense = Id(entry.SensesOS[0]);
        var proposal = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Gloss: "not (copula)",
            AnalysisWritingSystem: Anal(_cache), Definition: "negative copula")));
        var second = Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);

        Assert.Equal(2, entry.MorphoSyntaxAnalysesOC.Count);
        Assert.Equal(_copula.ToGuid(), Get<IMoInflAffMsa>(_cache, second).PartOfSpeechRA.Guid);
        Assert.Equal(_verb.ToGuid(), Get<IMoInflAffMsa>(_cache, _firstMsa).PartOfSpeechRA.Guid);
        Assert.Equal(2, entry.SensesOS.Count);
        Assert.Equal(_firstMsa.ToGuid(), entry.SensesOS[0].MorphoSyntaxAnalysisRA.Guid);
        Assert.Equal(second.ToGuid(), entry.SensesOS[1].MorphoSyntaxAnalysisRA.Guid);
        Assert.Equal("not (copula)", entry.SensesOS[1].Gloss.get_String(_cache.DefaultAnalWs).Text);

        var third = Created(ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, _copula), Senses: [firstSense]))),
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        Assert.Equal(third.ToGuid(), entry.SensesOS[0].MorphoSyntaxAnalysisRA.Guid);
        // LibLCM drops an analysis once no sense uses it, which is why the first one is gone here.
        Assert.Equal(new[] { second.ToGuid(), third.ToGuid() }.Order(), entry.MorphoSyntaxAnalysesOC.Select(msa => msa.Guid).Order());
    }

    [Fact]
    public void AStemAnalysisOnAnAffixAnAffixAnalysisOnAStemAndASenseOfAnotherEntryAreRefused()
    {
        var stem = AddStemDirect(_cache, "kaun", _verb);
        var other = Get<ILexEntry>(_cache, stem.Entry);
        var foreign = Id(other.SensesOS[0]);

        var onAffix = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _copula))));
        Assert.Contains("affix form", onAffix.Message, StringComparison.Ordinal);
        var onStem = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(stem.Entry, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula))));
        Assert.Contains("stem form", onStem.Message, StringComparison.Ordinal);
        var wrongSense = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Senses: [foreign])));
        Assert.Contains("does not belong to entry", wrongSense.Message, StringComparison.Ordinal);
        var unmade = Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => AddMorphoSyntaxAnalysisIntentParser.Parse(
            System.Text.Json.JsonSerializer.SerializeToElement(new { entry = _suffix.Value, msa = new { kind = "derivational", category = _copula.Value } })));
        Assert.Contains("or null to make none", unmade.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADerivationalAnalysisCanNameItsHostClassAndOtherKindsAndForeignClassesAreRefused()
    {
        var hostClass = AddInflectionClassDirect(_cache, _verb, "Class 1");
        var copulaClass = AddInflectionClassDirect(_cache, _copula, "Copula class");
        var derivational = new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _verb, _copula);
        var created = Created(ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "host", AnalysisWritingSystem: Anal(_cache),
                FromInflectionClass: hostClass))), LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        Assert.Equal(hostClass.ToGuid(), Get<IMoDerivAffMsa>(_cache, created).FromInflectionClassRA.Guid);

        var foreign = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "x", AnalysisWritingSystem: Anal(_cache), FromInflectionClass: copulaClass)));
        Assert.Contains("does not belong to the category", foreign.Message, StringComparison.Ordinal);
        var inflectional = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb), Gloss: "x",
                AnalysisWritingSystem: Anal(_cache), FromInflectionClass: hostClass)));
        Assert.Contains("only a derivational msa", inflectional.Message, StringComparison.Ordinal);
        var parsed = JsonSerializer.SerializeToElement(new { entry = _suffix.Value,
            msa = new { kind = "unclassified", category = _verb.Value }, fromInflectionClass = hostClass.Value });
        Assert.Throws<ContractParseException>(() => AddMorphoSyntaxAnalysisIntentParser.Parse(parsed));
        var parsedTo = JsonSerializer.SerializeToElement(new { entry = _suffix.Value,
            msa = new { kind = "unclassified", category = _verb.Value }, toInflectionClass = copulaClass.Value });
        Assert.Throws<ContractParseException>(() => AddMorphoSyntaxAnalysisIntentParser.Parse(parsedTo));
        var validTo = JsonSerializer.SerializeToElement(new { entry = _suffix.Value,
            msa = new { kind = "derivational", category = _verb.Value, toCategory = _copula.Value },
            toInflectionClass = copulaClass.Value });
        Assert.Equal(copulaClass, AddMorphoSyntaxAnalysisIntentParser.Parse(validTo).ToInflectionClass);
    }

    [Fact]
    public void AGlossNeedsItsWritingSystemAndADefinitionNeedsAGloss()
    {
        var entry = JsonSerializer.SerializeToElement(new { entry = _suffix.Value,
            msa = new { kind = "inflectional", category = _copula.Value }, gloss = "x" });
        Assert.Throws<ContractParseException>(() => AddMorphoSyntaxAnalysisIntentParser.Parse(entry));
        var definition = JsonSerializer.SerializeToElement(new { entry = _suffix.Value,
            msa = new { kind = "inflectional", category = _copula.Value }, definition = "x" });
        Assert.Throws<ContractParseException>(() => AddMorphoSyntaxAnalysisIntentParser.Parse(definition));
        var extra = JsonSerializer.SerializeToElement(new { entry = _suffix.Value,
            msa = new { kind = "inflectional", category = _copula.Value }, surprise = true });
        Assert.Throws<ContractParseException>(() => AddMorphoSyntaxAnalysisIntentParser.Parse(extra));
    }

    [Fact]
    public void AnAnalysisNoSenseWouldUseIsRefused()
    {
        var neither = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula))));
        Assert.Contains("'senses' or 'gloss'", neither.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIdenticalAnalysisIsRefusedButADifferentFromClassOnTheSameEntryPasses()
    {
        var gloss = Anal(_cache);
        var same = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb), Gloss: "again",
                AnalysisWritingSystem: gloss)));
        Assert.Contains("identical analysis", same.Message, StringComparison.Ordinal);
        var retry = JsonAssert.ParseAfter(same.Message, "compose-add-sense with ");
        JsonAssert.HasMember(retry, "entry", _suffix.Value);
        JsonAssert.HasMember(retry, "analysis", _firstMsa.Value);
        var bySenses = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb),
                Senses: [Id(Get<ILexEntry>(_cache, _suffix).SensesOS[0])])));
        JsonAssert.HasKey(JsonAssert.ParseAfter(bySenses.Message, "compose-set-sense-msa with "), "sense");

        var one = AddInflectionClassDirect(_cache, _verb, "Class 1");
        var two = AddInflectionClassDirect(_cache, _verb, "Class 2");
        var derivational = new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _verb, _copula);
        ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "one", AnalysisWritingSystem: gloss, FromInflectionClass: one)));
        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "one again", AnalysisWritingSystem: gloss, FromInflectionClass: one)));
        var other = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "two", AnalysisWritingSystem: gloss, FromInflectionClass: two)));
        Assert.Equal(two.ToGuid(), Get<IMoDerivAffMsa>(_cache, Created(other,
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create)).FromInflectionClassRA.Guid);

        var toOne = AddInflectionClassDirect(_cache, _copula, "To Class 1");
        var toTwo = AddInflectionClassDirect(_cache, _copula, "To Class 2");
        var firstTo = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "to one", AnalysisWritingSystem: gloss, FromInflectionClass: one,
                ToInflectionClass: toOne)));
        Assert.Equal(toOne.ToGuid(), Get<IMoDerivAffMsa>(_cache, Created(firstTo,
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create)).ToInflectionClassRA.Guid);
        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "to one again", AnalysisWritingSystem: gloss, FromInflectionClass: one,
                ToInflectionClass: toOne)));
        var secondTo = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "to two", AnalysisWritingSystem: gloss, FromInflectionClass: one,
                ToInflectionClass: toTwo)));
        Assert.Equal(toTwo.ToGuid(), Get<IMoDerivAffMsa>(_cache, Created(secondTo,
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create)).ToInflectionClassRA.Guid);

        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _verb, ToCategory: null),
                Gloss: "no to category", AnalysisWritingSystem: gloss, ToInflectionClass: toOne)));
        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb),
                Gloss: "wrong kind", AnalysisWritingSystem: gloss, ToInflectionClass: toOne)));

        // Wrong category and missing id for toInflectionClass are refused.
        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "wrong cat", AnalysisWritingSystem: gloss, ToInflectionClass: one)));
        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(_suffix, derivational, Gloss: "missing id", AnalysisWritingSystem: gloss,
                ToInflectionClass: CanonicalId.Mint())));

        // Existing derivational MSA without ToInflectionClassRA vs new one with ToInflectionClass (and reverse).
        CanonicalId AddDerivationalSuffix(string form) => Created(ApplyDirect(_cache,
            AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form,
                Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), form, Anal(_cache),
                new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _verb)))), LexDbEntriesOperationKinds.Create);
        var noToEntry = AddDerivationalSuffix("kaba");
        var withToFirst = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(noToEntry, derivational, Gloss: "with to", AnalysisWritingSystem: gloss, ToInflectionClass: toOne)));
        Assert.Equal(toOne.ToGuid(), Get<IMoDerivAffMsa>(_cache, Created(withToFirst,
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create)).ToInflectionClassRA.Guid);
        var withoutToSecond = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(noToEntry, derivational, Gloss: "without to", AnalysisWritingSystem: gloss)));
        Assert.Null(Get<IMoDerivAffMsa>(_cache, Created(withoutToSecond,
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create)).ToInflectionClassRA);
        var reverseWithoutToFirst = AddDerivationalSuffix("keba");
        ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(reverseWithoutToFirst, derivational, Gloss: "without to first", AnalysisWritingSystem: gloss)));
        var reverseWithToSecond = ApplyDirect(_cache, AddMorphoSyntaxAnalysisComposer.Build(_cache,
            new(reverseWithoutToFirst, derivational, Gloss: "with to second", AnalysisWritingSystem: gloss,
                ToInflectionClass: toOne)));
        Assert.Equal(toOne.ToGuid(), Get<IMoDerivAffMsa>(_cache, Created(reverseWithToSecond,
            LexEntryMorphoSyntaxAnalysesOperationKinds.Create)).ToInflectionClassRA.Guid);
    }

    [Fact]
    public void MovingTheLastSenseOffAnAnalysisSaysItGoesAwayAndIsRefusedWhileAProhibitionOrABundleStillUsesIt()
    {
        var entry = Get<ILexEntry>(_cache, _suffix);
        var firstSense = Id(entry.SensesOS[0]);
        var move = new AddMorphoSyntaxAnalysisIntent(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Senses: [firstSense]);

        var clean = AddMorphoSyntaxAnalysisComposer.Build(_cache, move);
        var repoint = Assert.Single(clean, op => op.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis);
        Assert.Contains("removes that analysis", repoint.Rationale, StringComparison.Ordinal);
        Assert.Contains(_firstMsa.Value, repoint.Rationale, StringComparison.Ordinal);

        var (_, stem, _) = AddStemDirect(_cache, "kaun", _verb);
        var prohibition = Created(ApplyDirect(_cache, AuthorAdhocProhibitionComposer.Build(_cache,
            new("morpheme", _firstMsa, [stem], "anywhere"))), AdhocProhibitionCreateOperationKinds.Create);
        var byProhibition = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache, move));
        Assert.Contains("ad hoc prohibition", byProhibition.Message, StringComparison.Ordinal);
        Assert.Contains("leaving it out of 'senses'", byProhibition.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("compose-change-affix-kind", byProhibition.Message, StringComparison.Ordinal);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => Get<ICmObject>(_cache, prohibition).Delete());

        var bundle = AddBundle(_firstMsa);
        var byBundle = Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache, move));
        Assert.Contains("morph bundle", byBundle.Message, StringComparison.Ordinal);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => Get<ICmObject>(_cache, bundle).Delete());
    }

    [Fact]
    public void MovingTheLastSenseOffASlottedAnalysisIsAllowedAndTheRationaleNamesTheSlotsThatGoWithIt()
    {
        var entry = Get<ILexEntry>(_cache, _suffix);
        var slot = Created(ApplyDirect(_cache, AuthorAffixSlotComposer.Build(_cache,
            new AuthorAffixSlotIntent(_verb, "Outer", Anal(_cache), true))), PartOfSpeechAffixSlotsOperationKinds.Create);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<IMoInflAffMsa>(_cache, _firstMsa).SlotsRC.Add(Get<IMoInflAffixSlot>(_cache, slot)));
        var operations = AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Senses: [Id(entry.SensesOS[0])]));
        var repoint = Assert.Single(operations, op => op.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis);
        Assert.Contains("membership of slot", repoint.Rationale, StringComparison.Ordinal);
        Assert.Contains("Outer", repoint.Rationale, StringComparison.Ordinal);
        Assert.Contains(slot.ToGuid().ToString("D"), repoint.Rationale, StringComparison.Ordinal);
    }

    [Fact]
    public void SensesMovedTogetherAreCountedAsASetAndABundleOfAMovedSenseDoesNotBlock()
    {
        var entry = Get<ILexEntry>(_cache, _suffix);
        var second = AddSenseOn(entry, _firstMsa);
        var both = new AddMorphoSyntaxAnalysisIntent(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Senses: [Id(entry.SensesOS[0]), second]);
        var (_, stem, _) = AddStemDirect(_cache, "kaun", _verb);
        var prohibition = Created(ApplyDirect(_cache, AuthorAdhocProhibitionComposer.Build(_cache,
            new("morpheme", _firstMsa, [stem], "anywhere"))), AdhocProhibitionCreateOperationKinds.Create);
        // Moving just one of the two leaves the other on the old analysis, so the prohibition does not matter.
        var one = AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Senses: [second]));
        Assert.All(one.Where(op => op.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis),
            op => Assert.DoesNotContain("removes that analysis", op.Rationale, StringComparison.Ordinal));
        // Moving both together empties the old analysis, which the prohibition still uses.
        Assert.Throws<InvalidOperationException>(() => AddMorphoSyntaxAnalysisComposer.Build(_cache, both));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => Get<ICmObject>(_cache, prohibition).Delete());

        var set = AddMorphoSyntaxAnalysisComposer.Build(_cache, both);
        var repoints = set.Where(op => op.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis).ToArray();
        Assert.Equal(2, repoints.Length);
        Assert.All(repoints, op => Assert.Contains("removes that analysis", op.Rationale, StringComparison.Ordinal));

        // A bundle whose own sense moves does not block: LibLCM retargets it with the sense.
        var bundle = AddBundle(_firstMsa);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<IWfiMorphBundle>(_cache, bundle).SenseRA = entry.SensesOS[0]);
        var bundled = AddMorphoSyntaxAnalysisComposer.Build(_cache, new(_suffix,
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _copula), Senses: [Id(entry.SensesOS[0]), second]));
        Assert.NotEmpty(bundled);
    }

    private CanonicalId AddSenseOn(ILexEntry entry, CanonicalId msa)
    {
        ILexSense sense = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            sense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = Get<IMoMorphSynAnalysis>(_cache, msa);
        });
        return Id(sense);
    }

    private CanonicalId AddBundle(CanonicalId msa)
    {
        IWfiMorphBundle bundle = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var wordform = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                TsStringUtils.MakeString("ig", _cache.DefaultVernWs));
            var analysis = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            bundle = _cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MsaRA = Get<IMoMorphSynAnalysis>(_cache, msa);
        });
        return Id(bundle);
    }
}
