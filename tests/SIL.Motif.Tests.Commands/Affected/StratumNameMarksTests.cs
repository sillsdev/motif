using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>FieldWorks places entries, rules and affix templates in strata by name, so a listed name's change is unbounded.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class StratumNameMarksTests(PristineProjectFixture pristine)
{
    private const string Rule = "rule";
    private const string Template = "template";

    // The Baseline and after-grammar share object ids, as a Dry Run's copy does.
    private sealed record Sides(LcmCache Before, LcmCache After, Dictionary<string, Guid> Ids) : IDisposable
    {
        public void Dispose()
        {
            Before.Dispose();
            After.Dispose();
        }
    }

    private static void Edit(LcmCache cache, Action change) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, change);

    private static string Parameters(string? strata) => "<ParserParameters><ActiveParser>HC</ActiveParser><HC>" +
        (strata is null ? "" : "<Strata>" + strata + "</Strata>") + "</HC></ParserParameters>";

    private Sides Build(string? parserParameters, Action<LcmCache>? arrange = null)
    {
        var before = pristine.NewScratch();
        var services = before.ServiceLocator;
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        Edit(before, () =>
        {
            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            before.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            pos.AffixTemplatesOS.Add(template);
            template.Name.set_String(before.DefaultAnalWs, TsStringUtils.MakeString("Person", before.DefaultAnalWs));
            ids[Template] = template.Guid;
            var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
            before.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            rule.Name.set_String(before.DefaultAnalWs, TsStringUtils.MakeString("Harmony", before.DefaultAnalWs));
            ids[Rule] = rule.Guid;
            before.LangProject.MorphologicalDataOA.ParserParameters = parserParameters;
            arrange?.Invoke(before);
        });
        new FwDataProjectLoader().SavePrivate(before);
        var after = new ScratchCacheFactory().CreateFromFileCopy(before.ProjectId.Path,
            MachineScope.UniqueScratch("stratum-marks-"));
        return new Sides(before, after, ids);
    }

    private static OperationEnvelope Op(string kind, Guid target) => new(CanonicalId.Mint("op/"), kind,
        target: CanonicalId.FromGuid(target), after: JsonSerializer.SerializeToElement(new { }));

    private static void Rename(Sides sides, string key, string name) => Edit(sides.After, () =>
    {
        var named = sides.After.ServiceLocator.ObjectRepository.GetObject(sides.Ids[key]);
        var text = TsStringUtils.MakeString(name, sides.After.DefaultAnalWs);
        if (named is IMoInflAffixTemplate template) template.Name.set_String(sides.After.DefaultAnalWs, text);
        else ((IPhRegularRule)named).Name.set_String(sides.After.DefaultAnalWs, text);
    });

    private static OperationDisposition Disposition(Sides sides, string kind, Guid target) =>
        Assert.Single(AffectedMarks.Compute([Op(kind, target)], sides.Before, sides.After).Operations).Disposition;

    [Theory]
    [InlineData(PhSegmentRuleNameOperationKinds.SetName, Rule, "Renamed")]
    [InlineData(PhSegmentRuleNameOperationKinds.ClearName, Rule, "")]
    [InlineData(MoInflAffixTemplateNameOperationKinds.SetName, Template, "Renamed")]
    [InlineData(MoInflAffixTemplateNameOperationKinds.ClearName, Template, "")]
    public void ARenameMarksNoWordWithoutStrataAndIsUnboundedWhenStrataListsIt(string kind, string key, string name)
    {
        using (var sides = Build(Parameters(null)))
        {
            Rename(sides, key, name);
            Assert.Equal(OperationDisposition.Inert, Disposition(sides, kind, sides.Ids[key]));
        }
        using (var sides = Build(Parameters("(Early, Harmony, Person)")))
        {
            Rename(sides, key, name);
            Assert.Equal(OperationDisposition.Unmarkable, Disposition(sides, kind, sides.Ids[key]));
        }
    }

    [Theory]
    [InlineData("Harmony", OperationDisposition.Unmarkable)]
    [InlineData("Renamed", OperationDisposition.Unmarkable)]
    [InlineData("Elsewhere", OperationDisposition.Inert)]
    public void ARenameIsUnboundedWhenStrataListsItsNameBeforeOrAfter(string listed, OperationDisposition expected)
    {
        using var sides = Build(Parameters(listed));
        Rename(sides, Rule, "Renamed");

        Assert.Equal(expected, Disposition(sides, PhSegmentRuleNameOperationKinds.SetName, sides.Ids[Rule]));
    }

    [Theory]
    [InlineData("<ParserParameters><HC>", "<ParserParameters><HC>")]
    [InlineData("<ParserParameters><HC/></ParserParameters>", "<ParserParameters><HC><Strata>Early</Strata></HC></ParserParameters>")]
    public void UnreadableOrChangedStrataIsTreatedAsSet(string before, string after)
    {
        using var sides = Build(before);
        Edit(sides.After, () => sides.After.LangProject.MorphologicalDataOA.ParserParameters = after);
        Rename(sides, Rule, "Renamed");

        Assert.Equal(OperationDisposition.Unmarkable,
            Disposition(sides, PhSegmentRuleNameOperationKinds.SetName, sides.Ids[Rule]));
    }

    private static void AddRule(LcmCache cache, string name)
    {
        var rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
        cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
        rule.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
    }

    private static void NameCompound(LcmCache cache, IMoCompoundRule rule, string name) =>
        rule.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));

    private static IMoCompoundRule AddCompound(LcmCache cache, string name)
    {
        var rule = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
        cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
        NameCompound(cache, rule, name);
        return rule;
    }

    // The kind is inert by itself, so only the Strata comparison can make it unbounded.
    private static OperationDisposition Compared(Sides sides) =>
        Disposition(sides, PhSegmentRuleNameOperationKinds.SetName, sides.Ids[Rule]);

    [Theory]
    [InlineData("Joined", OperationDisposition.Unmarkable)]
    [InlineData("Linked", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Inert)]
    public void ACompoundRuleRenameIsUnboundedWhenStrataListsItsName(string listed, OperationDisposition expected)
    {
        using var sides = Build(Parameters(listed), cache => AddCompound(cache, "Joined"));
        Edit(sides.After, () => NameCompound(sides.After,
            sides.After.LangProject.MorphologicalDataOA.CompoundRulesOS.Last(), "Linked"));

        Assert.Equal(expected, Compared(sides));
    }

    [Theory]
    [InlineData("Second", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Inert)]
    public void CreatingAnObjectWithAListedNameIsUnbounded(string listed, OperationDisposition expected)
    {
        using var sides = Build(Parameters(listed));
        Edit(sides.After, () => AddCompound(sides.After, "Second"));

        Assert.Equal(expected, Compared(sides));
    }

    [Theory]
    [InlineData("Harmony", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Inert)]
    public void DeletingAnObjectWithAListedNameIsUnbounded(string listed, OperationDisposition expected)
    {
        using var sides = Build(Parameters(listed), cache => AddRule(cache, "Other"));
        Edit(sides.After, () => sides.After.LangProject.PhonologicalDataOA.PhonRulesOS.RemoveAt(0));

        Assert.Equal(expected, Disposition(sides, PhSegmentRuleNameOperationKinds.SetName,
            sides.After.LangProject.PhonologicalDataOA.PhonRulesOS[0].Guid));
    }

    [Fact]
    public void AListedNameThatIsNotDecomposedStillMatches()
    {
        using var sides = Build(Parameters("Harmoni\u00e9"));
        Rename(sides, Rule, "Harmoni\u00e9");

        Assert.Equal(OperationDisposition.Unmarkable, Compared(sides));
    }

    [Theory]
    [InlineData("Other", OperationDisposition.Inert)]
    [InlineData("Harmony", OperationDisposition.Unmarkable)]
    public void ReorderingListedRulesIsUnboundedOnlyWhenTheyShareAName(string second, OperationDisposition expected)
    {
        using var sides = Build(Parameters("(Early, Harmony, Other)"), cache => AddRule(cache, second));
        Edit(sides.After, () =>
        {
            var rules = sides.After.LangProject.PhonologicalDataOA.PhonRulesOS;
            rules.MoveTo(rules.Count - 1, rules.Count - 1, rules, 0);
        });

        Assert.Equal(expected, Compared(sides));
    }

    private ILexEntry Entry(LcmCache cache) =>
        cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);

    private static void SetCitationForm(LcmCache cache, ILexEntry entry, string form) =>
        entry.CitationForm.set_String(cache.DefaultVernWs, TsStringUtils.MakeString(form, cache.DefaultVernWs));

    // "zerka2" is listed with a homograph number that the entry here does not show.
    [Theory]
    [InlineData(null, OperationDisposition.Inert)]
    [InlineData("zerka2", OperationDisposition.Unmarkable)]
    [InlineData("zumo", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Inert)]
    public void ACitationFormEditIsUnboundedWhenStrataListsTheHeadword(string? listed, OperationDisposition expected)
    {
        using var sides = Build(Parameters(listed), cache => SetCitationForm(cache, Entry(cache), "zerka"));
        Edit(sides.After, () => SetCitationForm(sides.After, Entry(sides.After), "zumo"));

        Assert.Equal(expected,
            Disposition(sides, LexEntryCitationFormOperationKinds.SetCitationForm, pristine.Seed.FirstEntryId));
    }

    [Theory]
    [InlineData(null, OperationDisposition.Inert)]
    [InlineData("zerka2", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Inert)]
    public void ANewHomographNumberIsUnboundedWhenStrataListsTheHeadword(string? listed, OperationDisposition expected)
    {
        using var sides = Build(Parameters(listed),
            cache => SetCitationForm(cache, Entry(cache), "zerka"));
        Edit(sides.After, () => Entry(sides.After).HomographNumber = 2);

        Assert.Equal(expected,
            Disposition(sides, "writingSystems/langProject/setHomographWs", sides.Before.LangProject.Guid));
    }

    [Theory]
    [InlineData(null, OperationDisposition.Marked)]
    [InlineData("-zerka", OperationDisposition.Unmarkable)]
    [InlineData("-zumo", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Marked)]
    public void ALexemeFormEditKeepsItsMarksUnlessStrataListsTheHeadword(string? listed, OperationDisposition expected)
    {
        void Form(LcmCache cache, string form) => Entry(cache).LexemeFormOA.Form
            .set_String(cache.DefaultVernWs, TsStringUtils.MakeString(form, cache.DefaultVernWs));
        using var sides = Build(Parameters(listed), cache =>
        {
            var suffix = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphSuffix);
            suffix.Prefix = "-";
            Entry(cache).LexemeFormOA.MorphTypeRA = suffix;
            SetCitationForm(cache, Entry(cache), "");
            Form(cache, "zerka");
        });
        Edit(sides.After, () => Form(sides.After, "zumo"));

        Assert.Equal(expected, Disposition(sides, "grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId));
    }

    // PanGloss writes the default markers whatever the project's morph type holds.
    [Theory]
    [InlineData("-zerka", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Marked)]
    public void AListedDefaultMarkerNameMatchesWhenTheProjectChangedTheMarker(string listed, OperationDisposition expected)
    {
        void Form(LcmCache cache, string form) => Entry(cache).LexemeFormOA.Form
            .set_String(cache.DefaultVernWs, TsStringUtils.MakeString(form, cache.DefaultVernWs));
        using var sides = Build(Parameters(listed), cache =>
        {
            var suffix = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphSuffix);
            suffix.Prefix = "+";
            Entry(cache).LexemeFormOA.MorphTypeRA = suffix;
            SetCitationForm(cache, Entry(cache), "");
            Form(cache, "zerka");
        });
        Edit(sides.After, () => Form(sides.After, "zumo"));

        Assert.Equal(expected, Disposition(sides, "grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId));
    }

    // PanGloss drops a lexeme form with no morph type and names the entry by its first alternate form.
    [Theory]
    [InlineData("alta", OperationDisposition.Unmarkable)]
    [InlineData("elsewhere", OperationDisposition.Marked)]
    public void AListedAlternateFormNameMatchesWhenTheLexemeFormHasNoType(string listed, OperationDisposition expected)
    {
        Guid alternate = default;
        using var sides = Build(Parameters(listed), cache =>
        {
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            Entry(cache).AlternateFormsOS.Add(form);
            form.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("alta", cache.DefaultVernWs));
            form.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
            alternate = form.Guid;
            Entry(cache).LexemeFormOA.MorphTypeRA = null;
            SetCitationForm(cache, Entry(cache), "");
        });
        Edit(sides.After, () => ((IMoForm)sides.After.ServiceLocator.ObjectRepository.GetObject(alternate)).Form
            .set_String(sides.After.DefaultVernWs, TsStringUtils.MakeString("alto", sides.After.DefaultVernWs)));

        Assert.Equal(expected, Disposition(sides, "grammar/moForm/setForm", alternate));
    }

    // PanGloss's name moves between the lexeme form and the alternate while the forms stay the same.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALexemeFormGainingOrLosingItsTypeIsUnboundedWhenStrataListsAnAlternate(bool loses)
    {
        static IMoMorphType Stem(LcmCache cache) => cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
            .GetObject(MoMorphTypeTags.kguidMorphStem);
        using var sides = Build(Parameters("alta"), cache =>
        {
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            Entry(cache).AlternateFormsOS.Add(form);
            form.MorphTypeRA = Stem(cache);
            form.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("alta", cache.DefaultVernWs));
            Entry(cache).LexemeFormOA.MorphTypeRA = loses ? Stem(cache) : null;
            SetCitationForm(cache, Entry(cache), "");
        });
        Edit(sides.After, () => Entry(sides.After).LexemeFormOA.MorphTypeRA = loses ? null : Stem(sides.After));

        Assert.Equal(OperationDisposition.Unmarkable, Compared(sides));
    }

    private static void SetForm(LcmCache cache, IMoForm form, string text) =>
        form.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString(text, cache.DefaultVernWs));

    // FieldWorks' name and PanGloss's name trade places, so the same two names are there on both sides.
    [Theory]
    [InlineData("moti", "sona")]
    [InlineData("sona", "moti")]
    public void SwappingATypelessLexemeFormWithItsAlternateIsUnbounded(string lexeme, string other)
    {
        Guid alternate = default;
        using var sides = Build(Parameters("moti"), cache =>
        {
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            Entry(cache).AlternateFormsOS.Add(form);
            form.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
            SetForm(cache, form, other);
            alternate = form.Guid;
            Entry(cache).LexemeFormOA.MorphTypeRA = null;
            SetForm(cache, Entry(cache).LexemeFormOA, lexeme);
            SetCitationForm(cache, Entry(cache), "");
        });
        Edit(sides.After, () =>
        {
            SetForm(sides.After, Entry(sides.After).LexemeFormOA, other);
            SetForm(sides.After, (IMoForm)sides.After.ServiceLocator.ObjectRepository.GetObject(alternate), lexeme);
        });

        Assert.Equal(OperationDisposition.Unmarkable, Compared(sides));
    }

    // A saved project holds the spaces as empty, so both sides are named by the lexeme form.
    [Fact]
    public void ACitationFormOfOnlySpacesCountsAsEmpty()
    {
        using var sides = Build(Parameters("moti"), cache =>
        {
            SetForm(cache, Entry(cache).LexemeFormOA, "moti");
            SetCitationForm(cache, Entry(cache), "");
        });
        Edit(sides.After, () => SetCitationForm(sides.After, Entry(sides.After), "   "));

        Assert.Equal(OperationDisposition.Inert, Compared(sides));
    }
}
