using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An inflection class reads with its tree, its stems, their analyses and forms, and the affix forms restricted to it.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class GrammarReadInflectionClassTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose() => _cache.Dispose();

    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;

    private sealed record Seed(IMoInflClass Parent, IMoInflClass Child, IMoInflClass Other, ILexEntry Plain, ILexEntry Exceptional,
        ILexEntry Named, ILexEntry ChildStem, ILexEntry Affix, IMoInflAffixSlot Slot, ICmPossibility Exception,
        IFsClosedFeature Feature, IFsSymFeatVal Value, IMoStemName StemName);

    private Seed Build(int extraStems = 0)
    {
        Seed? seed = null;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
            _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            verb.Name.set_String(_cache.DefaultAnalWs, "Verb");
            IMoInflClass Class(string name, ICmObject owner)
            {
                var cls = services.GetInstance<IMoInflClassFactory>().Create();
                if (owner is IMoInflClass parentClass) parentClass.SubclassesOC.Add(cls);
                else verb.InflectionClassesOC.Add(cls);
                cls.Name.set_String(_cache.DefaultAnalWs, name);
                cls.Abbreviation.set_String(_cache.DefaultAnalWs, name.ToLowerInvariant());
                return cls;
            }
            var parent = Class("Conj1", verb);
            var child = Class("Conj1a", parent);
            var other = Class("Conj2", verb);
            var stemName = services.GetInstance<IMoStemNameFactory>().Create();
            verb.StemNamesOC.Add(stemName);
            stemName.Name.set_String(_cache.DefaultAnalWs, "OBL");
            var data = _cache.LangProject.MorphologicalDataOA;
            data.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var exception = services.GetInstance<ICmPossibilityFactory>().Create();
            data.ProdRestrictOA.PossibilitiesOS.Add(exception);
            exception.Name.set_String(_cache.DefaultAnalWs, "Syncopates");
            var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            _cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(_cache.DefaultAnalWs, "Number");
            var value = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            value.Name.set_String(_cache.DefaultAnalWs, "PL");

            var types = services.GetInstance<IMoMorphTypeRepository>();
            ILexEntry Stem(string form, string gloss, IMoInflClass cls)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphStem),
                    TsStringUtils.MakeString(form, _cache.DefaultVernWs), gloss, SandboxGenericMSA.Create(MsaType.kStem, verb));
                ((IMoStemMsa)entry.MorphoSyntaxAnalysesOC.Single()).InflectionClassRA = cls;
                return entry;
            }
            var plain = Stem("pend", "love", parent);
            var exceptional = Stem("sek", "follow", parent);
            var exceptionalMsa = (IMoStemMsa)exceptional.MorphoSyntaxAnalysesOC.Single();
            exceptionalMsa.ProdRestrictRC.Add(exception);
            exceptionalMsa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var spec = services.GetInstance<IFsClosedValueFactory>().Create();
            exceptionalMsa.MsFeaturesOA.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            spec.ValueRA = value;
            var named = Stem("lal", "sleep", parent);
            var obl = services.GetInstance<IMoStemAllomorphFactory>().Create();
            named.AlternateFormsOS.Add(obl);
            obl.MorphTypeRA = named.LexemeFormOA.MorphTypeRA;
            obl.Form.set_String(_cache.DefaultVernWs, "lel");
            obl.StemNameRA = stemName;
            var childStem = Stem("zim", "swim", child);
            Stem("kula", "eat", other);
            for (var i = 0; i < extraStems; i++) Stem($"x{i:D3}", "extra", parent);

            var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            verb.AffixSlotsOC.Add(slot);
            slot.Name.set_String(_cache.DefaultAnalWs, "Tense");
            var affix = services.GetInstance<ILexEntryFactory>().Create(types.GetObject(MoMorphTypeTags.kguidMorphSuffix),
                TsStringUtils.MakeString("a", _cache.DefaultVernWs), "PRS", SandboxGenericMSA.Create(MsaType.kInfl, verb));
            ((IMoInflAffMsa)affix.MorphoSyntaxAnalysesOC.Single()).SlotsRC.Add(slot);
            ((IMoAffixAllomorph)affix.LexemeFormOA).InflectionClassesRC.Add(parent);
            seed = new Seed(parent, child, other, plain, exceptional, named, childStem, affix, slot, exception, feature, value, stemName);
        });
        return seed!;
    }

    private GrammarReadResponse Read(GrammarReadRequest request) => GrammarReadProjectionBuilder.Build(_cache, request);

    private GrammarInflectionClassRead Class(IMoInflClass cls, bool stems = false, bool recursive = false, int limit = 25, string? cursor = null) =>
        Assert.IsType<GrammarInflectionClassRead>(Assert.Single(Read(new GrammarReadRequest("p", GrammarReadKind.inflection_class,
            Id: Id(cls), Cursor: cursor, Limit: limit, Stems: stems, Recursive: recursive)).Items));

    [Fact]
    public void AClassListsItsParentSubclassesAndCountsWithoutReadingEveryStem()
    {
        var seed = Build();

        var listed = Read(new GrammarReadRequest("p", GrammarReadKind.inflection_class));
        var parent = Assert.IsType<GrammarInflectionClassRead>(Assert.Single(listed.Items, item => item.Id == Id(seed.Parent)));
        var child = Assert.IsType<GrammarInflectionClassRead>(Assert.Single(listed.Items, item => item.Id == Id(seed.Child)));

        Assert.Equal("Conj1", parent.Name);
        Assert.Equal("conj1", parent.Abbreviation);
        Assert.Equal("Verb", parent.Category!.Name);
        Assert.Null(parent.Parent);
        Assert.Equal([Id(seed.Child)], parent.Subclasses.Select(sub => sub.Id));
        Assert.Equal(3, parent.StemCount);
        Assert.Equal(1, parent.RestrictedAffixFormCount);
        Assert.Null(parent.Stems);
        Assert.Equal(Id(seed.Parent), child.Parent!.Id);
        Assert.Equal("Verb", child.Category!.Name);
        Assert.Equal(1, child.StemCount);
    }

    [Fact]
    public void AStemsReadReturnsEveryStemWithItsAnalysisFormsAndFlagsAndEqualsThePerEntryRead()
    {
        var seed = Build();

        var read = Class(seed.Parent, stems: true);

        Assert.Equal(["lal", "pend", "sek"], read.Stems!.Select(stem => stem.Headword));
        foreach (var stem in read.Stems!)
        {
            var entry = Assert.IsType<GrammarLexicalEntryRead>(Assert.Single(Read(new GrammarReadRequest("p",
                GrammarReadKind.lexical_entry, Id: stem.EntryId)).Items));
            Assert.Equal(entry.Msas!.Single().Id, stem.Msa.Id);
            Assert.Equal(entry.Msas!.Single().ExceptionFeatures, stem.Msa.ExceptionFeatures);
            Assert.Equal(entry.Msas!.Single().InflectionFeatures?.Count, stem.Msa.InflectionFeatures?.Count);
            Assert.Equal(entry.AlternateForms.Prepend(entry.LexemeForm!).Select(form => form.Id), stem.Allomorphs.Select(form => form.Id));
            Assert.Equal(Id(seed.Parent), stem.Msa.InflectionClass!.Id);
            Assert.Equal("Verb", stem.Msa.PartOfSpeech!.Name);
        }
        var exceptional = read.Stems!.Single(stem => stem.EntryId == Id(seed.Exceptional));
        Assert.Equal("follow", exceptional.Gloss);
        Assert.False(exceptional.DoNotUseForParsing);
        Assert.Equal(["Syncopates"], exceptional.Msa.ExceptionFeatures!.Select(feature => feature.Name));
        var specification = Assert.Single(exceptional.Msa.InflectionFeatures!);
        Assert.Equal("Number", specification.Feature.Name);
        Assert.Equal("PL", specification.Value!.Name);
        var named = read.Stems!.Single(stem => stem.EntryId == Id(seed.Named));
        Assert.Equal(["OBL"], named.Allomorphs.Where(form => form.StemName is not null).Select(form => form.StemName!.Name));
        Assert.Null(read.Stems!.Single(stem => stem.EntryId == Id(seed.Plain)).Msa.ExceptionFeatures);
    }

    [Fact]
    public void ADoNotUseForParsingEntryIsFlagged()
    {
        var seed = Build();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => seed.Plain.DoNotUseForParsing = true);

        var read = Class(seed.Parent, stems: true);

        Assert.True(read.Stems!.Single(stem => stem.EntryId == Id(seed.Plain)).DoNotUseForParsing);
        Assert.False(read.Stems!.Single(stem => stem.EntryId == Id(seed.Named)).DoNotUseForParsing);
    }

    [Fact]
    public void AStemsReadListsTheAffixFormsRestrictedToTheClassWithTheSlotsTheirEntryFills()
    {
        var seed = Build();

        var restricted = Assert.Single(Class(seed.Parent, stems: true).RestrictedAffixForms!);

        Assert.Equal(Id(seed.Affix), restricted.EntryId);
        Assert.Equal("-a", restricted.Headword);
        Assert.Equal([Id(seed.Parent)], restricted.Form.InflectionClasses.Select(cls => cls.Id));
        Assert.Equal(["Tense"], restricted.Slots.Select(slot => slot.Name));
        Assert.Empty(Class(seed.Other, stems: true).RestrictedAffixForms!);
    }

    [Fact]
    public void NamingTheParentListsSubclassStemsOnlyWhenRecursiveIsGiven()
    {
        var seed = Build();

        var direct = Class(seed.Parent, stems: true);
        var recursive = Class(seed.Parent, stems: true, recursive: true);
        var subclass = Class(seed.Child, stems: true);

        Assert.DoesNotContain(direct.Stems!, stem => stem.EntryId == Id(seed.ChildStem));
        Assert.Equal(3, direct.StemCount);
        Assert.Contains(recursive.Stems!, stem => stem.EntryId == Id(seed.ChildStem));
        Assert.Equal(4, recursive.StemCount);
        Assert.Equal(Id(seed.Child), recursive.Stems!.Single(stem => stem.EntryId == Id(seed.ChildStem)).Msa.InflectionClass!.Id);
        Assert.Equal(Id(seed.Parent), subclass.Parent!.Id);
        Assert.Equal([Id(seed.ChildStem)], subclass.Stems!.Select(stem => stem.EntryId));
    }

    [Fact]
    public void AClassWithManyStemsPagesStemsThenRestrictedFormsInOneOpenWithoutGapsOrRepeats()
    {
        var seed = Build(extraStems: 47);
        var rows = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var response = Read(new GrammarReadRequest("p", GrammarReadKind.inflection_class, Id: Id(seed.Parent), Stems: true,
                Limit: 20, Cursor: cursor));
            var read = (GrammarInflectionClassRead)Assert.Single(response.Items);
            Assert.Equal(50, read.StemCount);
            rows.AddRange(read.Stems!.Select(stem => stem.Msa.Id));
            rows.AddRange(read.RestrictedAffixForms!.Select(form => form.Form.Id));
            cursor = response.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(51, rows.Count);
        Assert.Equal(rows.Count, rows.Distinct().Count());
    }
}
