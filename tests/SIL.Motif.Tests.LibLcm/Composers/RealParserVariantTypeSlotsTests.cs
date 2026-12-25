using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Verifies against the pinned PanGloss parser that a Motif-authored <c>LexEntryInflType</c> exempts an irregular
/// variant from an obligatory template slot when and only when <c>SlotsRC</c> lists that slot.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RealParserVariantTypeSlotsTests(PristineProjectFixture pristine, ITestOutputHelper output) : IDisposable
{
    private static readonly string[] Letters = ["p", "a", "l", "i", "t", "k", "u", "n", "m", "e", "o"];
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [RealParserFact]
    public async Task IrregularVariantParsesBareOnlyWhenVariantTypeSlotsListsTheObligatorySlot()
    {
        RealParserProject.PrepareForParsing(_cache, Letters);
        var ws = Anal(_cache);
        var vern = Vern(_cache);
        var verb = Created(ApplyOps(_cache, AuthorPartOfSpeechComposer.Build(_cache,
            new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var tenseSlot = SlotId(_cache, verb, "TENSE", optional: false);
        ApplyOps(_cache, AuthorAffixTemplateComposer.Build(_cache,
            new AuthorAffixTemplateIntent(verb, "Verb template", ws, [], [tenseSlot], true)));

        var main = AddStem(_cache, "palit", verb);
        var mainSense = Id(Get<ILexEntry>(_cache, main.Entry).SensesOS[0]);
        var past = AddSuffix(_cache, "en", verb, tenseSlot);

        var parentType = EnsureParentVariantType();
        var createdType = ApplyOps(_cache, AuthorVariantTypeComposer.Build(_cache,
            new AuthorVariantTypeIntent("Past irregular", ws, Abbreviation: "pst.irr", GlossAppend: ".PST",
                Parent: parentType)));
        var variantType = Created(createdType, LexEntryInflTypeOperationKinds.Create);

        var variant = ApplyOps(_cache, AuthorVariantEntryComposer.Build(_cache,
            new AuthorVariantEntryIntent(mainSense, variantType, "palo", vern,
                MorphType(MoMorphTypeTags.kguidMorphStem))));
        var variantForm = Created(variant, LexEntryLexemeFormOperationKinds.CreateLexemeForm);

        var path = Save();
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);

        // Regular stem requires the obligatory slot.
        Assert.Empty(await Readings(tracer, path, "palit"));
        Assert.Equal([[main.Form, past.Form]], await Readings(tracer, path, "paliten"));

        // Without SlotsRC, the irregular variant cannot stand bare and still takes the regular affix.
        Assert.Empty(await Readings(tracer, path, "palo"));
        Assert.Equal([[variantForm, past.Form]], await Readings(tracer, path, "paloen"));

        // Editing SlotsRC to list the obligatory slot exempts the variant and blocks the regular affix.
        ApplyOps(_cache, EditVariantTypeComposer.Build(_cache,
            new EditVariantTypeIntent(variantType, ws, "Past irregular", Slots: [tenseSlot])));
        path = Save();

        Assert.Equal([[variantForm]], await Readings(tracer, path, "palo"));
        Assert.Empty(await Readings(tracer, path, "paloen"));
        Assert.Empty(await Readings(tracer, path, "palit"));
        Assert.Equal([[main.Form, past.Form]], await Readings(tracer, path, "paliten"));
    }

    [RealParserFact]
    public async Task NewlyAuthoredVariantTypeWithSlotsAndInflFeatsExemptsItsVariantImmediately()
    {
        RealParserProject.PrepareForParsing(_cache, Letters);
        var ws = Anal(_cache);
        var vern = Vern(_cache);
        var verb = Created(ApplyOps(_cache, AuthorPartOfSpeechComposer.Build(_cache,
            new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var feature = ApplyOps(_cache, AuthorInflectionFeatureComposer.Build(_cache,
            new("Tense", ws, [new("PST"), new("PRS")], null, [verb])));
        var tenseFeat = Created(feature, FsFeatureSystemFeaturesOperationKinds.Create);
        var pstVal = feature.Operations.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create)
            .Select(op => op.EntityId!.Value).First();

        var tenseSlot = SlotId(_cache, verb, "TENSE", optional: false);
        ApplyOps(_cache, AuthorAffixTemplateComposer.Build(_cache,
            new AuthorAffixTemplateIntent(verb, "Verb template", ws, [], [tenseSlot], true)));

        var main = AddStem(_cache, "palit", verb);
        var mainSense = Id(Get<ILexEntry>(_cache, main.Entry).SensesOS[0]);
        var past = AddSuffix(_cache, "en", verb, tenseSlot);

        var parentType = EnsureParentVariantType();
        var createdType = ApplyOps(_cache, AuthorVariantTypeComposer.Build(_cache,
            new AuthorVariantTypeIntent("Past irregular", ws, Abbreviation: "pst.irr", GlossAppend: ".PST",
                Parent: parentType, Slots: [tenseSlot], Features: [new(tenseFeat, pstVal)])));
        var variantType = Created(createdType, LexEntryInflTypeOperationKinds.Create);

        var variant = ApplyOps(_cache, AuthorVariantEntryComposer.Build(_cache,
            new AuthorVariantEntryIntent(mainSense, variantType, "kamo", vern,
                MorphType(MoMorphTypeTags.kguidMorphStem))));
        var variantForm = Created(variant, LexEntryLexemeFormOperationKinds.CreateLexemeForm);

        var path = Save();
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);

        Assert.Equal([[variantForm]], await Readings(tracer, path, "kamo"));
        Assert.Empty(await Readings(tracer, path, "kamoen"));
        Assert.Equal([[main.Form, past.Form]], await Readings(tracer, path, "paliten"));
    }

    private CanonicalId EnsureParentVariantType()
    {
        ILexEntryType parent = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var list = _cache.LangProject.LexDbOA.VariantEntryTypesOA;
            if (list is null)
            {
                list = services.GetInstance<ICmPossibilityListFactory>().Create();
                _cache.LangProject.LexDbOA.VariantEntryTypesOA = list;
            }
            parent = list.PossibilitiesOS.OfType<ILexEntryType>().FirstOrDefault() ??
                services.GetInstance<ILexEntryTypeFactory>().Create();
            if (parent.Owner is null)
            {
                list.PossibilitiesOS.Add(parent);
                parent.Name.set_String(_cache.DefaultAnalWs, "Irregularly Inflected Form");
            }
        });
        return Id(parent);
    }

    private (CanonicalId Entry, CanonicalId Form, CanonicalId Msa) AddSuffix(
        LcmCache cache, string form, CanonicalId pos, CanonicalId slot)
    {
        var authored = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(
            form, Vern(cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), "PST", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, pos, Slots: [slot]))));
        return (
            Created(authored, LexDbEntriesOperationKinds.Create),
            Created(authored, LexEntryLexemeFormOperationKinds.CreateLexemeForm),
            Created(authored, LexEntryMorphoSyntaxAnalysesOperationKinds.Create));
    }

    private static CanonicalId SlotId(LcmCache cache, CanonicalId pos, string name, bool optional) =>
        Created(ApplyOps(cache, AuthorAffixSlotComposer.Build(cache,
            new AuthorAffixSlotIntent(pos, name, Anal(cache), optional))),
            PartOfSpeechAffixSlotsOperationKinds.Create);

    private string Save()
    {
        new FwDataProjectLoader().SavePrivate(_cache);
        return _cache.ProjectId.Path;
    }

    private async Task<CanonicalId[][]> Readings(PanGlossTracer tracer, string path, string word)
    {
        var outcome = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(path, word, CancellationToken.None));
        Assert.True(outcome.Details!.SearchCompleted, word);
        var readings = outcome.Document!.Analyses
            .Select(analysis => analysis.Morphs
                .Select(morph => CanonicalId.FromGuid(Guid.Parse(morph.FormId!)))
                .ToArray())
            .OrderBy(morphs => string.Join("+", morphs.Select(id => id.Value)), StringComparer.Ordinal)
            .ToArray();
        output.WriteLine($"{word}: {string.Join(" ; ", readings.Select(r => string.Join("+", r.Select(m => m.Value))))}");
        return readings;
    }
}
