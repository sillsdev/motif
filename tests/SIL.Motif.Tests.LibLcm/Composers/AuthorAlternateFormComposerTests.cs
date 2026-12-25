using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Alternate forms authored with <see cref="AuthorAlternateFormComposer"/>: each carries its own conditions,
/// and malformed intents leave the project as it was.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AuthorAlternateFormComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _category;
    private readonly PristineProjectFixture _pristine;

    public AuthorAlternateFormComposerTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _cache = pristine.NewScratch();
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private AuthorAlternateFormIntent Prefix(CanonicalId entry, string form = "mw",
        IReadOnlyList<CanonicalId>? environments = null, IReadOnlyList<CanonicalId>? classes = null,
        Placement? placement = null) => new(entry, form, Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphPrefix),
        environments, classes, placement);

    // Two runs of one authoring session mint different ids; the manifest names what they create the same way.
    private string CreatedRowOf(LcmCache cache, byte salt)
    {
        var next = 0;
        CanonicalId Mint() => CanonicalId.FromGuid(new Guid(++next, salt, salt, [1, 2, 3, 4, 5, 6, 7, 8]));
        var category = CanonicalId.FromGuid(_pristine.Seed.PartOfSpeechId);
        var entryOperations = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(
            "m", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), "gloss", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category), null, null, null), Mint);
        var entryProposal = ApplyOps(cache, entryOperations);
        var entry = Created(entryProposal, LexDbEntriesOperationKinds.Create);
        var alternate = AuthorAlternateFormComposer.Build(cache, new AuthorAlternateFormIntent(entry, "mw", Vern(cache),
            MorphType(MoMorphTypeTags.kguidMorphStem), null, null, null), Mint);
        var operations = entryOperations.Concat(alternate).ToArray();
        var aliases = ReadingManifestFormat.CreatedAliases(operations);
        var sense = Created(entryProposal, LexEntrySensesOperationKinds.Create);
        var msa = Created(entryProposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var lexemeForm = Created(entryProposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        var alternateForm = Created(Proposal(alternate.ToArray()), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var signature = new ReadingSignature([
            new ReadingMorpheme(entry.Value, sense.Value, [], ReadingSenseStatus.Resolved, msa.Value, lexemeForm.Value,
                null, true, null, []),
            new ReadingMorpheme(entry.Value, null, [sense.Value, entry.Value], ReadingSenseStatus.Ambiguous, msa.Value,
                alternateForm.Value, null, true, null, [])]);
        var row = ReadingManifestFormat.Row("w", signature, 1, aliases);
        foreach (var id in new[] { entry, sense, msa, lexemeForm, alternateForm })
            Assert.DoesNotContain(id.Value, row);
        return row;
    }

    [Fact]
    public void EveryObjectAnAuthoringSessionCreatesIsNamedTheSameWayWhateverIdsItMinted()
    {
        using var second = _pristine.NewScratch();

        var first = CreatedRowOf(_cache, 1);
        Assert.Equal(first, CreatedRowOf(second, 2));
        foreach (var label in new[] { "created:0", "created:1", "created:2", "created:3", "created:4" })
            Assert.Contains(label, first);
    }

    [Fact]
    public void ARestrictedAffixAlternate_LeavesTheLexemeFormAloneAndCopiesNothingFromIt()
    {
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var class34 = AddInflectionClass(_cache, _category, "3/4");
        var environment = EnvironmentWithPattern("/ _ #");
        var entryProposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "m", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "CL1", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _category), null, [class34], null)));
        var entry = Created(entryProposal, LexDbEntriesOperationKinds.Create);
        var lexemeForm = Get<ILexEntry>(_cache, entry).LexemeFormOA!;
        var senses = Get<ILexEntry>(_cache, entry).SensesOS.Count;
        var msas = Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Count;
        var entries = _cache.LangProject.LexDbOA.Entries.Count();

        var operations = AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw", [environment], [class12]));
        var proposal = Proposal(operations.Reverse().ToArray());
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "alternate-form-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var reloadedEntry = Get<ILexEntry>(_cache, entry);
        var alternate = Assert.IsAssignableFrom<IMoAffixAllomorph>(Assert.Single(reloadedEntry.AlternateFormsOS));
        Assert.Equal(Created(proposal, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms).ToGuid(), alternate.Guid);
        Assert.Equal([class12.ToGuid()], alternate.InflectionClassesRC.Select(item => item.Guid));
        Assert.Equal([environment.ToGuid()], alternate.PhoneEnvRC.Select(item => item.Guid));
        var incumbent = Assert.IsAssignableFrom<IMoAffixAllomorph>(reloadedEntry.LexemeFormOA);
        Assert.Equal(lexemeForm.Guid, incumbent.Guid);
        Assert.Equal([class34.ToGuid()], incumbent.InflectionClassesRC.Select(item => item.Guid));
        Assert.Empty(incumbent.PhoneEnvRC);
        Assert.Equal(senses, reloadedEntry.SensesOS.Count);
        Assert.Equal(msas, reloadedEntry.MorphoSyntaxAnalysesOC.Count);
        Assert.Equal(entries, _cache.LangProject.LexDbOA.Entries.Count());

        var digest = BaselineSemanticDigest.Compute(_cache);
        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        var reloaded = Assert.IsAssignableFrom<IMoAffixAllomorph>(Assert.Single(Get<ILexEntry>(reopened, entry).AlternateFormsOS));
        Assert.Equal([class12.ToGuid()], reloaded.InflectionClassesRC.Select(item => item.Guid));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(reopened));
    }

    [Fact]
    public void EveryLinkDependsOnTheFormCreate_AndTheCreateNamesThePlacement()
    {
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu")));
        var existing = Id(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));

        var operations = AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mw", [environment], [class12], new Placement(null, existing)));

        var create = Assert.Single(operations, operation =>
            operation.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        Assert.Equal(new Placement(null, existing), create.Placement);
        Assert.Equal(3, operations.Count);
        foreach (var link in operations.Where(operation => operation != create))
        {
            Assert.Equal(create.EntityId, link.Target);
            Assert.Equal([create.OperationId], link.DependsOn.Select(dependency => dependency.OperationId));
        }
    }

    [Fact]
    public void AStemAlternate_TakesEnvironmentsButNotInflectionClasses()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var (entry, _, _) = AddStem(_cache, "tu", _category, class12);
        var stem = new AuthorAlternateFormIntent(entry, "tw", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem),
            [environment]);

        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, stem));

        var alternate = Assert.IsAssignableFrom<IMoStemAllomorph>(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));
        Assert.Equal([environment.ToGuid()], alternate.PhoneEnvRC.Select(item => item.Guid));
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            AuthorAlternateFormComposer.Build(_cache, stem with { Environments = null, InflectionClasses = [class12] }));
        Assert.Contains("only an affix form takes 'inflectionClasses'", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAffixAlternateOfADerivationalAffixRefusesInflectionClassesNamingTheRestrictionComposer()
    {
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var derived = AddCategory(_cache, "Adjective");
        var created = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("mi", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "mi", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, derived))));
        var entry = Created(created, LexDbEntriesOperationKinds.Create);
        var intent = new AuthorAlternateFormIntent(entry, "me", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphPrefix));

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            AuthorAlternateFormComposer.Build(_cache, intent with { InflectionClasses = [class12] }));

        Assert.Contains("compose-edit-derivational-affix-restriction", refusal.Message, StringComparison.Ordinal);
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, intent));
    }

    [Fact]
    public void AnAffixAlternateUsesInflectionClassesForTheInflectionalMsaOfAMixedEntry()
    {
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var derived = AddCategory(_cache, "Adjective");
        var created = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("mi", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "mi", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, derived))));
        var entry = Created(created, LexDbEntriesOperationKinds.Create);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var inflectional = _cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Add(inflectional);
            inflectional.PartOfSpeechRA = Get<IPartOfSpeech>(_cache, _category);
        });

        var operations = AuthorAlternateFormComposer.Build(_cache, Prefix(entry, classes: [class12]));
        ApplyOps(_cache, operations);

        var alternate = Assert.IsAssignableFrom<IMoAffixAllomorph>(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));
        Assert.Equal([class12.ToGuid()], alternate.InflectionClassesRC.Select(item => item.Guid));
    }

    [Fact]
    public void AnEnvironmentNamingAnUnknownNaturalClassIsRefusedAndOneNamingAnAbbreviationIsAccepted()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var byName = EnvironmentWithPattern("/ [Vowels] _");
        var byAbbreviation = EnvironmentWithPattern("/ [V] _");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var vowels = _cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(vowels);
            vowels.Abbreviation.set_String(_cache.DefaultAnalWs, "V");
            vowels.Name.set_String(_cache.DefaultAnalWs, "Vowels");
        });

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw", [byName])));
        Assert.Contains("natural class 'Vowels'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("abbreviation", refusal.Message, StringComparison.Ordinal);
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw", [byAbbreviation])));
    }

    [Fact]
    public void AFormThatEndsWithTheMaterialItsEnvironmentConditionsOnStillComposes()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var beforeLinker = EnvironmentWithPattern("/ _ ng");

        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "pang", [beforeLinker])));
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "batung", [beforeLinker])));
    }

    [Fact]
    public void AnOrderThatLetsAnUnrestrictedFormShadowARestrictedOneIsRefusedWithTheNextStep()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu")));
        var plain = Id(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));
        var digest = BaselineSemanticDigest.Compute(_cache);

        var behind = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mw", [environment], placement: new Placement(plain, null))));
        Assert.Contains("never be selected", behind.Message, StringComparison.Ordinal);
        Assert.Contains("Place it before 'mu'", behind.Message, StringComparison.Ordinal);
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mw", [environment], placement: new Placement(null, plain))));

        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mw", [environment], placement: new Placement(null, plain))));
        var restricted = Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]);
        var ahead = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mx", placement: new Placement(null, restricted))));
        Assert.Contains("stop it from ever being selected", ahead.Message, StringComparison.Ordinal);
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mx", placement: new Placement(plain, null))));
        Assert.NotEqual(digest, BaselineSemanticDigest.Compute(_cache));
    }

    [Fact]
    public void AnAbstractUnconditionedFormAheadDoesNotBlockARestrictedOneButALoadedOneStillDoes()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu")));
        var plain = Id(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));
        var restrictedAfter = Prefix(entry, "mw", [environment], placement: new Placement(plain, null));
        Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, restrictedAfter));

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor,
            () => Get<ILexEntry>(_cache, entry).AlternateFormsOS[0].IsAbstract = true);
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, restrictedAfter));
        // With no placement a restricted form now goes to the end instead of before the dead form.
        var defaulted = Assert.Single(AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mw", [environment])), op => op.Placement is not null).Placement!;
        Assert.Equal(plain, defaulted.After);

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var form = Get<ILexEntry>(_cache, entry).AlternateFormsOS[0];
            form.IsAbstract = false;
            form.Form.set_String(_cache.DefaultVernWs, "");
        });
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, restrictedAfter));
    }

    [Fact]
    public void AStemFormOfEveryLoadedMorphTypeBlocksButAWrongTypeFormDoesNot()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddStem(_cache, "tu", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, new AuthorAlternateFormIntent(entry, "ta", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphStem), null, null, null)));
        var plain = Id(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));
        AuthorAlternateFormIntent Restricted() => new(entry, "tb", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem),
            [environment], null, new Placement(plain, null));
        void SetType(Guid type) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor,
            () => Get<ILexEntry>(_cache, entry).AlternateFormsOS[0].MorphTypeRA = Get<IMoMorphType>(_cache, MorphType(type)));

        foreach (var loaded in new[] { MoMorphTypeTags.kguidMorphClitic, MoMorphTypeTags.kguidMorphParticle,
            MoMorphTypeTags.kguidMorphProclitic, MoMorphTypeTags.kguidMorphBoundStem })
        {
            SetType(loaded);
            Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, Restricted()));
        }
        SetType(MoMorphTypeTags.kguidMorphPrefix);
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, Restricted()));
    }

    [Fact]
    public void AnInfixFormWithoutPositionsAndBracketedTextWithoutEnvironmentsAreNotBlockers()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu")));
        var plain = Id(Assert.Single(Get<ILexEntry>(_cache, entry).AlternateFormsOS));
        var restricted = Prefix(entry, "mw", [environment], placement: new Placement(plain, null));
        Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, restricted));

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(_cache, entry).AlternateFormsOS[0].Form.set_String(_cache.DefaultVernWs, "m[x"));
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, restricted));

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var form = Get<ILexEntry>(_cache, entry).AlternateFormsOS[0];
            form.Form.set_String(_cache.DefaultVernWs, "mu");
            form.MorphTypeRA = Get<IMoMorphType>(_cache, MorphType(MoMorphTypeTags.kguidMorphInfix));
        });
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, restricted));
    }

    [Fact]
    public void ClassConditionedAlternatesAheadOfARestrictedFormAreAcceptedButAnUnconditionedOneIsStillRefused()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var class34 = AddInflectionClass(_cache, _category, "3/4");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma", classes: [class12])));
        var first = Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]);

        // A class-conditioned form earlier in the order blocks a later one only for words of its class.
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mb", classes: [class34], placement: new Placement(first, null))));
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mc", [environment], placement: new Placement(Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[1]), null))));
        Assert.Equal(["ma", "mb", "mc"], Get<ILexEntry>(_cache, entry).AlternateFormsOS
            .Select(form => form.Form.BestVernacularAlternative.Text));

        // An unconditioned form still shadows everything after it.
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mu", placement: new Placement(Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[2]), null))));
        var unconditioned = Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[3]);
        var refusal = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "md", classes: [class12], placement: new Placement(unconditioned, null))));
        Assert.Contains("never be selected", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("no environments, positions, inflection classes, stem name or feature requirements", refusal.Message,
            StringComparison.Ordinal);

        // An unconditioned form may not go ahead of a class-conditioned one.
        var ahead = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mx", placement: new Placement(null, first))));
        Assert.Contains("stop it from ever being selected", ahead.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStaleClassOnADerivationalAffixAlternateDoesNotLetALaterRestrictedFormThrough()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var derived = AddCategory(_cache, "Adjective");
        var created = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("mi", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "mi", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, derived))));
        var entry = Created(created, LexDbEntriesOperationKinds.Create);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma")));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            ((IMoAffixAllomorph)Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]).InflectionClassesRC
                .Add(Get<IMoInflClass>(_cache, class12)));
        var stale = Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]);

        var refusal = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mb", [environment], placement: new Placement(stale, null))));

        Assert.Contains("never be selected", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStemNameConditionedAlternateAheadOfARestrictedFormIsAccepted()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddStem(_cache, "tu", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, new AuthorAlternateFormIntent(entry, "tv", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphStem))));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var name = _cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            Get<IPartOfSpeech>(_cache, _category).StemNamesOC.Add(name);
            var region = _cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            name.RegionsOC.Add(region);
            region.FeatureSpecsOC.Add(_cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create());
            ((IMoStemAllomorph)Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]).StemNameRA = name;
        });
        var named = Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]);

        var operations = AuthorAlternateFormComposer.Build(_cache, new AuthorAlternateFormIntent(entry, "tw", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphStem), [environment], Placement: new Placement(named, null)));

        Assert.NotEmpty(operations);
    }

    private ILexEntry Entry(CanonicalId id) => Get<ILexEntry>(_cache, id);

    private IMoStemName AddStemName(CanonicalId entry)
    {
        IMoStemName name = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            name = _cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            Get<IPartOfSpeech>(_cache, _category).StemNamesOC.Add(name);
            var region = _cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            name.RegionsOC.Add(region);
            region.FeatureSpecsOC.Add(_cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create());
        });
        return name;
    }

    [Fact]
    public void AnUnnamedStemFormBesideAStemNamedOneIsTheElsewhereFormAndConditioned()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddStem(_cache, "tu", _category);
        AuthorAlternateFormIntent Stem(string form, IReadOnlyList<CanonicalId>? environments = null, Placement? placement = null) =>
            new(entry, form, Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), environments, Placement: placement);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Stem("ta")));
        // A name without regions is never loaded by HermitCrab, so it conditions nothing.
        var empty = _cache.ServiceLocator.GetInstance<IMoStemNameFactory>();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var name = empty.Create();
            Get<IPartOfSpeech>(_cache, _category).StemNamesOC.Add(name);
            ((IMoStemAllomorph)Entry(entry).AlternateFormsOS[0]).StemNameRA = name;
        });
        var unnamed = Id(Entry(entry).AlternateFormsOS[0]);
        var refused = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Stem("tb", [environment], new Placement(unnamed, null))));
        Assert.Contains("never be selected", refused.Message, StringComparison.Ordinal);

        var named = AddStemName(entry);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            ((IMoStemAllomorph)Entry(entry).AlternateFormsOS[0]).StemNameRA = named);
        // The named form is conditioned; a later unnamed form is the elsewhere form, so it is conditioned too.
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Stem("tc", placement: new Placement(unnamed, null))));
        var elsewhere = Id(Entry(entry).AlternateFormsOS[1]);

        var operations = AuthorAlternateFormComposer.Build(_cache, Stem("td", [environment], new Placement(elsewhere, null)));

        Assert.NotEmpty(operations);
    }

    [Fact]
    public void AnAffixFormWithAnUnreadableEnvironmentIsUnconditionedButAStemFormKeepsItsReadableOnes()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var unreadable = EnvironmentWithPattern("/ # _ zzz");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma", [unreadable])));
        var first = Id(Entry(entry).AlternateFormsOS[0]);

        var refusal = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mb", [environment], placement: new Placement(first, null))));

        Assert.Contains("never be selected", refusal.Message, StringComparison.Ordinal);
        // The new form's own unreadable environment leaves it unrestricted, so it may not precede a restricted form.
        var (other, _, _) = AddInflectionalPrefix(_cache, "n", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(other, "na", [environment])));
        var ahead = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(other, "nb", [unreadable], placement: new Placement(null, Id(Entry(other).AlternateFormsOS[0])))));
        Assert.Contains("stop it from ever being selected", ahead.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APositionOrRequiredFeaturesConditionAnAffixAlternateAndTheRefusalNamesPositions()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma")));
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mb")));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var position = Get<IPhEnvironment>(_cache, environment);
            ((IMoAffixAllomorph)Entry(entry).AlternateFormsOS[0]).PositionRS.Add(position);
            var features = _cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            ((IMoAffixAllomorph)Entry(entry).AlternateFormsOS[1]).MsEnvFeaturesOA = features;
            features.FeatureSpecsOC.Add(_cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create());
        });
        var (positioned, featured) = (Id(Entry(entry).AlternateFormsOS[0]), Id(Entry(entry).AlternateFormsOS[1]));

        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mc", [environment], placement: new Placement(positioned, featured))));
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mc", [environment], placement: new Placement(featured, null))));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => ((IMoAffixAllomorph)Entry(entry).AlternateFormsOS[1]).MsEnvFeaturesOA = null);
        var bare = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "md", [environment], placement: new Placement(featured, null))));
        Assert.Contains("no environments, positions, inflection classes", bare.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAffixProcessAlternateWithClassesIsConditionedOnlyForAnInflectionalEntry()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ILexEntry owner = Entry(entry);
        IMoAffixProcess process = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            process = _cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
            owner.AlternateFormsOS.Add(process);
            // HCLoader drops a process with fewer than two input and output parts.
            process.InputOS.Add(_cache.ServiceLocator.GetInstance<IPhVariableFactory>().Create());
            process.InputOS.Add(_cache.ServiceLocator.GetInstance<IPhVariableFactory>().Create());
        });
        var placement = new Placement(Id(process), null);
        var unclassed = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mb", [environment], placement: placement)));
        Assert.Contains("never be selected", unclassed.Message, StringComparison.Ordinal);

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            process.InflectionClassesRC.Add(Get<IMoInflClass>(_cache, class12)));

        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mb", [environment], placement: placement)));
    }

    [Fact]
    public void ClassesConditionAnAlternateOfAnEntryWithBothAnInflectionalAndADerivationalAnalysis()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var derived = AddCategory(_cache, "Adjective");
        var created = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("mi", Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "mi", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, derived))));
        var entry = Created(created, LexDbEntriesOperationKinds.Create);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var inflectional = _cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            Entry(entry).MorphoSyntaxAnalysesOC.Add(inflectional);
            inflectional.PartOfSpeechRA = Get<IPartOfSpeech>(_cache, _category);
        });
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma", classes: [class12])));
        var first = Id(Entry(entry).AlternateFormsOS[0]);

        // The class holds in the inflectional analysis's rule, where a later restricted form can still be chosen.
        Assert.NotEmpty(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mb", [environment], placement: new Placement(first, null))));
    }

    [Fact]
    public void AHyphenInTheFormIsKeptExactlyAsWrittenAndNeverAddedOrStripped()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var solid = Assert.Single(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "an")),
            operation => operation.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        Assert.Equal("an", solid.After!.Value.GetProperty("text").GetString());
        var hyphen = Assert.Single(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "-an")),
            operation => operation.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        Assert.Equal("-an", hyphen.After!.Value.GetProperty("text").GetString());

        var proposal = ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "-an")));
        var stored = Get<IMoForm>(_cache, Created(proposal, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms));
        Assert.Equal("-an", stored.Form.get_String(_cache.DefaultVernWs).Text);
    }

    [Fact]
    public void ARestrictedLexemeFormBehindAnUnrestrictedAlternateIsRefusedWithTheSwapRecipe()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "m", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "CL1", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _category), null, null, [environment])));
        var entry = Created(proposal, LexDbEntriesOperationKinds.Create);
        var lexeme = Id(Get<ILexEntry>(_cache, entry).LexemeFormOA!);

        var shadow = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw")));
        Assert.Contains("lexeme form is always the last candidate", shadow.Message, StringComparison.Ordinal);
        Assert.Contains("compose-author-alternate-form help", shadow.Message, StringComparison.Ordinal);
        Created(ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mw", [environment]))), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var neighbour = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mx", [environment], placement: new Placement(lexeme, null))));
        Assert.Contains("Swapping the lexeme form with an alternate form", neighbour.Message, StringComparison.Ordinal);
    }

    private CanonicalId EnvironmentWithPattern(string pattern)
    {
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            environment = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString(pattern, _cache.DefaultVernWs);
        });
        return CanonicalId.FromGuid(environment.Guid);
    }

    [Fact]
    public void KindMismatchesAndUnsupportedEntriesAreRefused()
    {
        var (affixEntry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var (stemEntry, stemMsa, _) = AddStem(_cache, "tu", _category);
        var processEntry = AddEntryWithAffixProcess();
        var noForm = AddEntryWithoutLexemeForm();

        var stemOnAffix = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            new(affixEntry, "x", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem))));
        var affixOnStem = Assert.Throws<InvalidOperationException>(() =>
            AuthorAlternateFormComposer.Build(_cache, Prefix(stemEntry)));
        AuthorAlternateFormComposer.Build(_cache, Prefix(processEntry));
        var empty = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, Prefix(noForm)));

        Assert.Contains("makes a stem form but the entry's lexeme form is an affix", stemOnAffix.Message, StringComparison.Ordinal);
        Assert.Contains("makes an affix form but the entry's lexeme form is a stem", affixOnStem.Message, StringComparison.Ordinal);
        Assert.Contains("no stem or affix lexeme form", empty.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, Prefix(stemMsa)));
        Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, Prefix(CanonicalId.Mint())));
    }

    [Fact]
    public void BadFormsWritingSystemsAndConditionsAreRefusedBeforeAnythingIsAuthored()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var foreignClass = AddInflectionClass(_cache, AddCategory(_cache, "Other"), "other");
        var environment = EnvironmentWithPattern("/ _ #");
        var digest = BaselineSemanticDigest.Compute(_cache);

        AuthorAlternateFormIntent[] refused =
        [
            Prefix(entry) with { FormWritingSystem = "zz-notaws" },
            Prefix(entry) with { FormWritingSystem = Anal(_cache) == Vern(_cache) ? "zz" : Anal(_cache) },
            Prefix(entry) with { MorphType = CanonicalId.Mint() },
            Prefix(entry, environments: []),
            Prefix(entry, classes: []),
            Prefix(entry, environments: [environment, environment]),
            Prefix(entry, classes: [class12, class12]),
            Prefix(entry, environments: [class12]),
            Prefix(entry, classes: [environment]),
            Prefix(entry, classes: [foreignClass]),
            Prefix(entry, environments: [CanonicalId.Mint()]),
            Prefix(entry, placement: new Placement(CanonicalId.Mint(), null)),
        ];
        foreach (var intent in refused)
            Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache, intent));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(_cache));
    }

    [Fact]
    public void ANamedPlacementMustBeAdjacent()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw")));
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu",
            placement: new Placement(Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]), null))));
        var forms = Get<ILexEntry>(_cache, entry).AlternateFormsOS.Select(Id).ToArray();

        var gap = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mi", placement: new Placement(forms[0], forms[0]))));
        var leapfrog = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mi", placement: new Placement(forms[1], forms[0]))));

        Assert.Contains("not adjacent", gap.Message, StringComparison.Ordinal);
        Assert.Contains("not adjacent", leapfrog.Message, StringComparison.Ordinal);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mi", placement: new Placement(null, forms[0]))));
        Assert.Equal(forms[0], Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[1]));
    }

    [Fact]
    public void ASingleBeforeOrAfterNeighbourInTheMiddleOfTheListDerivesTheAdjacentGap()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma")));
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mb")));
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mc")));
        var initial = Get<ILexEntry>(_cache, entry).AlternateFormsOS.Select(Id).ToArray();

        var nonAdjacent = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mx", placement: new Placement(initial[0], initial[2]))));
        Assert.Contains("not adjacent", nonAdjacent.Message, StringComparison.Ordinal);

        var beforeMiddle = AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "m1", placement: new Placement(null, initial[1])));
        Assert.Equal(new Placement(initial[0], initial[1]), beforeMiddle[0].Placement);
        ApplyOps(_cache, beforeMiddle);

        var afterMiddle = AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "m2", placement: new Placement(initial[1], null)));
        Assert.Equal(new Placement(initial[1], initial[2]), afterMiddle[0].Placement);
        ApplyOps(_cache, afterMiddle);

        Assert.Equal(["ma", "m1", "mb", "m2", "mc"], Get<ILexEntry>(_cache, entry).AlternateFormsOS
            .Select(form => form.Form.BestVernacularAlternative.Text));
    }

    [Fact]
    public void WithoutAPlacementAnUnrestrictedFormGoesLastAndARestrictedFormGoesBeforeTheFirstUnrestrictedOne()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var other = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        string Order() => string.Join(",", Get<ILexEntry>(_cache, entry).AlternateFormsOS
            .Select(form => form.Form.BestVernacularAlternative.Text));

        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw")));
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu")));
        Assert.Equal("mw,mu", Order());

        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mi", environments: [environment])));
        Assert.Equal("mi,mw,mu", Order());
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "ma", environments: [other])));
        Assert.Equal("mi,ma,mw,mu", Order());

        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mo")));
        Assert.Equal("mi,ma,mw,mu,mo", Order());
        var middle = AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "me", environments: [environment]));
        var placement = Assert.Single(middle, operation => operation.Placement is not null).Placement!;
        Assert.Equal(Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[1]), placement.After);
        Assert.Equal(Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[2]), placement.Before);
    }

    [Fact]
    public void ARestrictedFormAfterTheLastRestrictedFormIsAppendedWhenNoFormIsUnrestricted()
    {
        var environment = EnvironmentWithPattern("/ _ #");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw", environments: [environment])));

        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu", environments: [environment])));

        Assert.Equal(["mw", "mu"], Get<ILexEntry>(_cache, entry).AlternateFormsOS
            .Select(form => form.Form.BestVernacularAlternative.Text));
    }

    [Fact]
    public void FailureAfterTheLinksRemovesTheForm()
    {
        var class12 = AddInflectionClass(_cache, _category, "1/2");
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var proposal = Proposal(AuthorAlternateFormComposer.Build(_cache, Prefix(entry, classes: [class12])));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var digest = BaselineSemanticDigest.Compute(_cache);

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(_cache, proposal, dryRun.Anchor,
            "alternate-form-tests", string.Empty, SIL.Motif.Contract.Requests.ApplyModes.Person, afterOperation: (_, operation) =>
            {
                if (operation.Kind == MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses)
                    throw new InvalidOperationException("injected after the link");
            }));

        Assert.Empty(Get<ILexEntry>(_cache, entry).AlternateFormsOS);
        Assert.Equal(digest, BaselineSemanticDigest.Compute(_cache));
    }

    [Theory]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw","morphType":"ID","placement":{}}""")]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw","morphType":"ID","placement":{"after":"ID","extra":"ID"}}""")]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw","morphType":"ID","gloss":"x"}""")]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw"}""")]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw","morphType":"ID","environments":[]}""")]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw","morphType":"ID","inflectionClasses":["ID","ID"]}""")]
    [InlineData("""{"entry":"ID","form":"mw","formWs":"sw","morphType":"ID","environments":["ID",5]}""")]
    [InlineData("""{"entry":"ID","form":7,"formWs":"sw","morphType":"ID"}""")]
    [InlineData("""{"entry":"not an id","form":"mw","formWs":"sw","morphType":"ID"}""")]
    public void IntentParser_IsClosed(string json)
    {
        using var document = JsonDocument.Parse(json.Replace("ID", CanonicalId.Mint().Value));

        Assert.ThrowsAny<Exception>(() => AuthorAlternateFormIntentParser.Parse(document.RootElement));
    }

    [Fact]
    public void IntentParser_ReadsEveryField()
    {
        var (entry, type, env, cls, after, before) = (CanonicalId.Mint(), CanonicalId.Mint(), CanonicalId.Mint(),
            CanonicalId.Mint(), CanonicalId.Mint(), CanonicalId.Mint());
        using var document = JsonDocument.Parse($$$"""
            {"entry":"{{{entry.Value}}}","form":"mw","formWs":"sw","morphType":"{{{type.Value}}}","environments":["{{{env.Value}}}"],
             "inflectionClasses":["{{{cls.Value}}}"],"placement":{"after":"{{{after.Value}}}","before":"{{{before.Value}}}"}}
            """);

        var intent = AuthorAlternateFormIntentParser.Parse(document.RootElement);

        Assert.Equal(new AuthorAlternateFormIntent(entry, "mw", "sw", type, [env], [cls], new Placement(after, before)).Placement,
            intent.Placement);
        Assert.Equal([env], intent.Environments);
        Assert.Equal([cls], intent.InflectionClasses);
        Assert.Equal(entry, intent.Entry);
    }

    private CanonicalId AddEntryWithAffixProcess()
    {
        ILexEntry entry = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            entry = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            entry.LexemeFormOA = _cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
        });
        return Id(entry);
    }

    private CanonicalId AddEntryWithoutLexemeForm()
    {
        ILexEntry entry = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            entry = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        return Id(entry);
    }
    [Fact]
    public void ALexemeFormOrAForeignFormAsANeighbourIsRefusedByNamingWhatItIs()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mw")));
        var lexeme = Id(Get<ILexEntry>(_cache, entry).LexemeFormOA!);
        var alternate = Id(Get<ILexEntry>(_cache, entry).AlternateFormsOS[0]);

        var beforeLexeme = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mi", placement: new Placement(null, lexeme))));
        var stranger = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(_cache,
            Prefix(entry, "mi", placement: new Placement(CanonicalId.Mint(), null))));

        Assert.Contains("names the lexeme form", beforeLexeme.Message, StringComparison.Ordinal);
        Assert.Contains("after the last alternate form", beforeLexeme.Message, StringComparison.Ordinal);
        Assert.Contains(alternate.Value, beforeLexeme.Message, StringComparison.Ordinal);
        Assert.Contains("is not an alternate form of this entry", stranger.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PlacementNormalizesDecodedIdentityAndPersistsTheGap()
    {
        var (entry, _, _) = AddInflectionalPrefix(_cache, "m", _category);
        var first = ApplyOps(_cache, AuthorAlternateFormComposer.Build(_cache, Prefix(entry)));
        var firstId = Created(first, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var anchor = CanonicalId.FromGuid(firstId.ToGuid(), "form:");
        var operations = AuthorAlternateFormComposer.Build(_cache, Prefix(entry, "mu", placement: new Placement(anchor, null)));
        Assert.Equal(firstId.Value, operations[0].Placement!.After!.Value.Value);
        ApplyOps(_cache, operations);
        Assert.Equal([firstId.ToGuid(), operations[0].EntityId!.Value.ToGuid()],
            Get<ILexEntry>(_cache, entry).AlternateFormsOS.Select(form => form.Guid));
        new FwDataProjectLoader().SavePrivate(_cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(_cache.ProjectId.Path);
        Assert.Equal([firstId.ToGuid(), operations[0].EntityId!.Value.ToGuid()],
            Get<ILexEntry>(reopened, entry).AlternateFormsOS.Select(form => form.Guid));
        Assert.Equal(firstId.Value, operations[0].Placement!.After!.Value.Value);

    }

}
