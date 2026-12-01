using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A project built with known numbers of every kind: the summary and each kind must equal them, and the summary must
/// fit the 2 KB bound whatever the grammar's size.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class InventoryQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-inventory-" + Guid.NewGuid().ToString("N"));
    private string _path = "";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string LinkData(Guid guid)
    {
        var link = new MarkdownObject
        {
            Kind = MarkdownObjectKind.InternalLink, Guid = guid,
            Url = FieldWorksLinks.ForTarget("proj", new FieldWorksLinkTarget("PhonologicalRuleEdit", guid)),
        };
        Assert.True(DefaultObjectMapper.Instance.TryCreateObjData(link, out var data, out _));
        return data;
    }

    private static void AddGuideSectionLinking(LcmCache cache, Guid target)
    {
        var services = cache.ServiceLocator;
        var list = services.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GdrReader.ListName, cache.DefaultAnalWs);
        var record = services.GetInstance<ICmPossibilityFactory>().Create();
        list.PossibilitiesOS.Add(record);
        record.Name.set_String(cache.DefaultAnalWs, "Prohibitions");
        record.Abbreviation.set_String(cache.DefaultAnalWs, "GDR-1");
        record.DiscussionOA = services.GetInstance<IStTextFactory>().Create();
        var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
        record.DiscussionOA.ParagraphsOS.Add(paragraph);
        var builder = TsStringUtils.MakeStrBldr();
        var props = TsStringUtils.MakePropsBldr();
        props.SetIntPropValues((int)FwTextPropType.ktptWs, 0, cache.DefaultAnalWs);
        props.SetStrPropValue((int)FwTextPropType.ktptObjData, LinkData(target));
        builder.Replace(0, 0, "rule", props.GetTextProps());
        paragraph.Contents = builder.GetString();
    }

    private void Capture(Action<LcmCache>? extra = null)
    {
        Directory.CreateDirectory(_root);
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                Seed(cache);
                extra?.Invoke(cache);
            });
            new FwDataProjectLoader().Save(cache);
            _path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    // Seeded by the fixture: one part of speech, two entries with distinct glosses and one stem analysis each.
    private static void Seed(LcmCache cache)
    {
        var services = cache.ServiceLocator;
        var analysis = cache.DefaultAnalWs;
        var vernacular = cache.DefaultVernWs;
        var noun = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().Single();
        var entries = services.GetInstance<ILexEntryRepository>().AllInstances().OrderBy(entry => entry.Guid).ToArray();
        var stemMsas = entries.Select(entry => entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single()).ToArray();

        // Three templates on two parts of speech.
        var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
        noun.SubPossibilitiesOS.Add(verb);
        verb.Name.set_String(analysis, "Verb");
        IMoInflAffixSlot Slot(IPartOfSpeech owner)
        {
            var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            owner.AffixSlotsOC.Add(slot);
            return slot;
        }
        IMoInflAffixTemplate Template(IPartOfSpeech owner)
        {
            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            owner.AffixTemplatesOS.Add(template);
            return template;
        }
        var full = Template(noun);
        full.PrefixSlotsRS.Add(Slot(noun));
        full.SuffixSlotsRS.Add(Slot(noun));
        Template(noun);
        Template(verb).SuffixSlotsRS.Add(Slot(verb));

        // Three classes, one with one stem.
        IMoInflClass Class(string name)
        {
            var item = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(item);
            item.Name.set_String(analysis, name);
            return item;
        }
        var classA = Class("A");
        var subclass = services.GetInstance<IMoInflClassFactory>().Create();
        classA.SubclassesOC.Add(subclass);
        var classB = Class("B");
        stemMsas[0].InflectionClassRA = classA;
        stemMsas[1].InflectionClassRA = classB;
        var third = services.GetInstance<ILexEntryFactory>().Create();
        var thirdMsa = services.GetInstance<IMoStemMsaFactory>().Create();
        third.MorphoSyntaxAnalysesOC.Add(thirdMsa);
        thirdMsa.InflectionClassRA = classB;
        var thirdSense = services.GetInstance<ILexSenseFactory>().Create();
        third.SensesOS.Add(thirdSense);
        thirdSense.Gloss.set_String(analysis, entries[0].SensesOS[0].Gloss.get_String(analysis).Text);

        // Phonology: two natural classes, one rule, three environments of which one spells a whole word.
        var phonology = cache.LangProject.PhonologicalDataOA;
        for (var index = 0; index < 2; index++)
            phonology.NaturalClassesOS.Add(services.GetInstance<IPhNCSegmentsFactory>().Create());
        phonology.PhonRulesOS.Add(services.GetInstance<IPhRegularRuleFactory>().Create());
        IPhEnvironment Environment(string pattern)
        {
            var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            phonology.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(pattern, vernacular);
            return environment;
        }
        var open = Environment("/ k _");
        Environment("/ _ a");
        Environment("/ # k a _ #");

        // Listed stem alternates: two use the one environment, one names none; one affix process.
        IMoStemAllomorph Alternate(ILexEntry owner, IPhEnvironment? environment)
        {
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            owner.AlternateFormsOS.Add(form);
            if (environment is not null) form.PhoneEnvRC.Add(environment);
            return form;
        }
        Alternate(entries[0], open);
        Alternate(entries[1], open);
        Alternate(entries[1], null);
        entries[0].AlternateFormsOS.Add(services.GetInstance<IMoAffixProcessFactory>().Create());

        // Features: one closed feature with two values.
        var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
        cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
        feature.ValuesOC.Add(services.GetInstance<IFsSymFeatValFactory>().Create());
        feature.ValuesOC.Add(services.GetInstance<IFsSymFeatValFactory>().Create());

        // Ad hoc prohibitions: three, one linked from a Guide section.
        var prohibitions = new List<IMoMorphAdhocProhib>();
        for (var index = 0; index < 3; index++)
        {
            var prohibition = services.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibitions.Add(prohibition);
        }
        AddGuideSectionLinking(cache, prohibitions.OrderBy(item => item.Guid).First().Guid);
    }

    [Fact]
    public void TheSummaryCountsEveryKindFromTheBaselineGrammar()
    {
        Capture();

        var read = InventoryQuery.Query(new InventoryRequest(_path));

        Assert.True(read.Succeeded, read.Refusal?.Message);
        var counts = read.Value!.Counts;
        Assert.Equal((2, 2, 3), (counts.PartsOfSpeech, counts.PartsOfSpeechWithTemplates, counts.Templates));
        Assert.Equal(3, counts.Slots);
        Assert.Equal((3, 1), (counts.InflectionClasses, counts.OneMemberInflectionClasses));
        Assert.Equal((2, 1, 1), (counts.NaturalClasses, counts.PhonologicalRules, counts.AffixProcesses));
        Assert.Equal((1, 2), (counts.Features, counts.FeatureValues));
        Assert.Equal((3, 1), (counts.AdhocProhibitions, counts.AdhocProhibitionsInGuide));
        Assert.Equal((3, 2, 1, 2), (counts.Entries, counts.Glosses, counts.GlossesOnManyEntries, counts.MostEntriesOnOneGloss));
        Assert.Equal((3, 3, 1, 1, 1), (counts.Environments, counts.ListedStemAlternates,
            counts.ListedStemAlternatesWithoutEnvironment, counts.EnvironmentsWithListedStemAlternates, counts.WholeWordEnvironments));
        Assert.Null(read.Value.Listing);
        Assert.Equal(["templates", "inflection-classes", "prohibitions", "glosses", "alternates", "whole-word-environments"],
            read.Value.Kinds.Select(kind => kind.Name));
        Assert.Equal([2, 3, 3, 1, 1, 1], read.Value.Kinds.Select(kind => kind.Rows));
    }

    [Fact]
    public void TheSummaryStaysUnderTwoKilobytes()
    {
        Capture();

        var json = JsonSerializer.Serialize(InventoryQuery.Query(new InventoryRequest(_path)).Value, MotifJson.CreateOptions());

        Assert.True(json.Length < 2048, $"The summary is {json.Length} characters.");
    }

    [Fact]
    public void EachKindListsTheRowsBehindItsCount()
    {
        Capture();

        InventoryListing Listing(string name) => InventoryQuery.Query(new InventoryRequest(_path, name)).Value!.Listing!;

        Assert.Equal([2, 1], Listing("templates").Rows.Select(row => row.Count));
        Assert.Equal(["2 slot(s)", "1 slot(s)"], Listing("templates").Rows.Select(row => row.Note));
        Assert.Equal([0, 1, 2], Listing("inflection-classes").Rows.Select(row => row.Count));
        Assert.Equal(["in a Guide section", "no Guide section", "no Guide section"],
            Listing("prohibitions").Rows.Select(row => row.Note).Order(StringComparer.Ordinal));
        Assert.Equal([2], Listing("glosses").Rows.Select(row => row.Count));
        Assert.Equal(["/ k _"], Listing("alternates").Rows.Select(row => row.Name));
        Assert.Equal([2], Listing("alternates").Rows.Select(row => row.Count));
        Assert.Equal([0], Listing("whole-word-environments").Rows.Select(row => row.Count));
        Assert.Equal(["/ # k a _ #"], Listing("whole-word-environments").Rows.Select(row => row.Name));
    }

    [Fact]
    public void TwoClassesWithOneNameAndGroupPageInIdOrderWhateverTheirEnumerationOrder()
    {
        Capture(cache =>
        {
            var noun = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().Single();
            for (var index = 0; index < 3; index++)
            {
                var twin = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
                noun.InflectionClassesOC.Add(twin);
                twin.Name.set_String(cache.DefaultAnalWs, "Twin");
            }
        });

        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var window = InventoryQuery.Query(new InventoryRequest(_path, "inflection-classes", Limit: 1, Cursor: cursor)).Value!.Listing!;
            ids.AddRange(window.Rows.Where(row => row.Name == "Twin").Select(row => row.Id!));
            cursor = window.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(3, ids.Count);
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
    }

    [Fact]
    public void TheSummaryNamesTheBaselineItCounted()
    {
        Capture();

        var baseline = InventoryQuery.Query(new InventoryRequest(_path)).Value!.Baseline;

        Assert.False(string.IsNullOrEmpty(baseline.Digest));
        Assert.True(baseline.CapturedUtc > DateTimeOffset.UtcNow.AddHours(-1));
    }

    [Fact]
    public void AKindWindowNamesItsNextCursorAndAnEmptyBaselineRefuses()
    {
        Capture();

        var first = InventoryQuery.Query(new InventoryRequest(_path, "prohibitions", Limit: 2)).Value!.Listing!;
        var second = InventoryQuery.Query(new InventoryRequest(_path, "prohibitions", Limit: 2, Cursor: first.NextCursor)).Value!.Listing!;

        Assert.Equal((3, 2), (first.Total, first.Returned));
        Assert.NotNull(first.NextCursor);
        Assert.Equal((1, null), (second.Returned, second.NextCursor));
    }

    [Fact]
    public void AnUnknownKindAndABadCursorRefuseWithTheirCodes()
    {
        Capture();

        Assert.Equal(RefusalCodes.InventoryUnknownKind, InventoryQuery.Query(new InventoryRequest(_path, "everything")).Refusal!.Code);
        Assert.Equal(RefusalCodes.PagingInvalid, InventoryQuery.Query(new InventoryRequest(_path, "glosses", Cursor: "!!")).Refusal!.Code);
        Assert.Equal(RefusalCodes.PagingInvalid, InventoryQuery.Query(new InventoryRequest(_path, "glosses", Limit: 0)).Refusal!.Code);
    }

    [Fact]
    public void AProjectWithNoBaselineRefusesWithBaselineMissing()
    {
        using var cache = pristine.NewScratch();
        new FwDataProjectLoader().Save(cache);

        var read = InventoryQuery.Query(new InventoryRequest(cache.ProjectId.Path));

        Assert.Equal("baseline.missing", read.Refusal!.Code);
    }
}
