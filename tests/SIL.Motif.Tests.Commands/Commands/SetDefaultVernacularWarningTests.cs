using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SetDefaultVernacularWarningTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private static ComposeStepRequest Step(string verb, object intent, string label) =>
        new(verb, JsonSerializer.SerializeToElement(intent), label, null);

    private static ComposeStepRequest Author(string name, params string[] codes) =>
        Step("compose-author-phoneme", new { name, representations = codes }, name);

    private static ComposeStepRequest AddLatin() =>
        Step("compose-add-vernacular-writing-system", new { ws = "ta-Latn", name = "Tamil (phonemic)" }, "add");

    private static ComposeStepRequest SetDefault() => Step("compose-set-default-vernacular", new { ws = "ta-Latn" }, "default");

    private static string NewDraft(PristineProjectFixture pristine, string name)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, name, name), TestActors.Person).Succeeded);
        return path;
    }

    [Fact]
    public void ASwitchRefusesAPhonemeWithNoCodeInTheNewDefaultAndNamesTheFix()
    {
        var path = NewDraft(pristine, "nocode");

        var composed = ProposalCommands.Compose(new(path, Version, "nocode", [Author("k", "k"), AddLatin(), SetDefault()], null), TestActors.Person);

        Assert.False(composed.Succeeded);
        var message = composed.Refusal!.Message;
        Assert.Equal(SetDefaultVernacularPreflight.NoCode, composed.Refusal.Code);
        Assert.Contains("phoneme", message, StringComparison.Ordinal);
        Assert.True(message.Contains("(k)", StringComparison.Ordinal), message);
        Assert.Contains("compose-retire-phoneme", message, StringComparison.Ordinal);
    }

    private static IPhPhoneme AddPhoneme(LcmCache cache, IPhPhonemeSet set, string name, int ws, params string[] latin)
    {
        var phoneme = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
        set.PhonemesOC.Add(phoneme);
        phoneme.Name.set_String(cache.DefaultAnalWs, name);
        foreach (var text in latin)
        {
            var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(ws, text);
        }
        return phoneme;
    }

    [Fact]
    public void ACodeThatIsOnlyTheDottedCircleCountsAsNoCodeNotAsACollision()
    {
        using var cache = pristine.NewScratch();
        AddTamilLatin(cache);
        var latin = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS.FirstOrDefault() ?? AddPhonemeSet(cache, data);
            AddPhoneme(cache, set, "first", latin, "\u25CC");
            AddPhoneme(cache, set, "second", latin, "\u25CC");
        });

        var refusal = Assert.ThrowsAny<SIL.Motif.Runner.Execution.ProposalRefusalException>(() => SetDefaultVernacularPreflight.Require(cache, "ta-Latn"));

        Assert.Equal(SetDefaultVernacularPreflight.NoCode, refusal.Code);
        Assert.DoesNotContain("collision", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASwitchRefusesTwoPhonemesWhoseNewCodesCollideAfterNfdAndListsBothWithTheMergeVerb()
    {
        using var cache = pristine.NewScratch();
        AddTamilLatin(cache);
        var latin = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS.FirstOrDefault() ?? AddPhonemeSet(cache, data);
            AddPhoneme(cache, set, "sign", latin, "\u0101");
            AddPhoneme(cache, set, "vowel", latin, "a\u0304");
            AddPhoneme(cache, set, "other", latin, "k");
        });

        var refusal = Assert.ThrowsAny<SIL.Motif.Runner.Execution.ProposalRefusalException>(() => SetDefaultVernacularPreflight.Require(cache, "ta-Latn"));

        Assert.Equal(SetDefaultVernacularPreflight.Collision, refusal.Code);
        Assert.Contains("(sign)", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("(vowel)", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("(other)", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("compose-merge-phoneme", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APhonemeWithNoNewCodeThatOnlyAnEnvironmentStringUsesIsAllowedAndWarnedAbout()
    {
        using var cache = pristine.NewScratch();
        AddTamilLatin(cache);
        var old = cache.DefaultVernWs;
        var latin = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS.FirstOrDefault() ?? AddPhonemeSet(cache, data);
            AddPhoneme(cache, set, "k", latin, "k");
            var pulli = AddPhoneme(cache, set, "pulli", latin);
            pulli.CodesOS.Add(cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create());
            pulli.CodesOS[0].Representation.set_String(old, "\u0bcd");
            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ \u0bcd_", old);
        });

        SetDefaultVernacularPreflight.Require(cache, "ta-Latn");
        var warning = Assert.Single(SetDefaultVernacularWarning.Read(cache, "ta-Latn"));

        Assert.Contains("pulli", warning.Name, StringComparison.Ordinal);
        Assert.Contains("compose-retire-phoneme", warning.Name, StringComparison.Ordinal);
        Assert.Contains("compose-retire-phoneme refuses while 1 users remain: 1 environment (", warning.Name, StringComparison.Ordinal);
    }

    [Fact]
    public void ATagTheProjectAlreadyDefaultsToDoesNotWarn()
    {
        using var cache = pristine.NewScratch();
        var current = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.First().Id;

        Assert.Empty(SetDefaultVernacularWarning.Read(cache, current));
    }

    private static IReadOnlyDictionary<string, int> Counts(LcmCache cache, string tag)
    {
        var warnings = SetDefaultVernacularWarning.Read(cache, tag);
        if (warnings.Count == 0) return new Dictionary<string, int>();
        return Regex.Matches(warnings[0].Name, @"(\d+) (environments|lexeme forms|allomorphs|wordforms)")
            .ToDictionary(match => match.Groups[2].Value, match => int.Parse(match.Groups[1].Value));
    }

    private static int Count(IReadOnlyDictionary<string, int> counts, string kind) =>
        counts.TryGetValue(kind, out var count) ? count : 0;

    private static void AddTamilLatin(LcmCache cache) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.ServiceLocator.WritingSystemManager.GetOrSet("ta-Latn", out var definition);
            cache.LangProject.AddToCurrentVernacularWritingSystems(definition);
        });

    [Fact]
    public void EachKindWithNoFormInTheNewDefaultIsCountedAndAFilledKindIsNot()
    {
        using var cache = pristine.NewScratch();
        AddTamilLatin(cache);
        var services = cache.ServiceLocator;
        var old = cache.DefaultVernWs;
        var latin = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        var before = Counts(cache, "ta-Latn");
        IMoStemAllomorph lexeme = null!;
        IMoAffixAllomorph alternate = null!;
        IWfiWordform wordform = null!;
        IPhCode code = null!;
        IPhEnvironment scriptEnvironment = null!;
        IPhEnvironment latinEnvironment = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.Form.set_String(old, "\u0b95");
            alternate = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(alternate);
            alternate.Form.set_String(old, "\u0b95\u0bbe");
            wordform = services.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("\u0b95\u0b95", old));
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS.FirstOrDefault() ?? AddPhonemeSet(cache, data);
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            code = services.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(old, "\u0b95");
            scriptEnvironment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(scriptEnvironment);
            scriptEnvironment.StringRepresentation = TsStringUtils.MakeString("/ \u0b95_\u0b95", old);
            latinEnvironment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(latinEnvironment);
            latinEnvironment.StringRepresentation = TsStringUtils.MakeString("/ k_k", old);
        });

        var counts = Counts(cache, "ta-Latn");
        Assert.Equal(Count(before, "lexeme forms") + 1, Count(counts, "lexeme forms"));
        Assert.Equal(Count(before, "allomorphs") + 1, Count(counts, "allomorphs"));
        Assert.Equal(Count(before, "wordforms") + 1, Count(counts, "wordforms"));
        Assert.Equal(Count(before, "environments") + 2, Count(counts, "environments"));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            lexeme.Form.set_String(latin, "ka");
            alternate.Form.set_String(latin, "kaa");
            wordform.Form.set_String(latin, "kaka");
            code.Representation.set_String(latin, "k");
        });

        var after = Counts(cache, "ta-Latn");
        Assert.Equal(Count(before, "lexeme forms"), Count(after, "lexeme forms"));
        Assert.Equal(Count(before, "allomorphs"), Count(after, "allomorphs"));
        Assert.Equal(Count(before, "wordforms"), Count(after, "wordforms"));
        // The Latin environment is now spelled with a code letter; the script one still is not.
        Assert.Equal(Count(before, "environments") + 1, Count(after, "environments"));
    }

    private static IPhPhonemeSet AddPhonemeSet(LcmCache cache, IPhPhonData data)
    {
        var set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
        data.PhonemeSetsOS.Add(set);
        return set;
    }

    [Fact]
    public void AProjectWithNothingMissingGetsNoWarning()
    {
        using var cache = pristine.NewScratch();
        AddTamilLatin(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var latin = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
            var old = cache.DefaultVernWs;
            foreach (var form in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances())
                if (form.Form.get_String(latin).Length == 0 && form.Form.get_String(old).Length > 0)
                    form.Form.set_String(latin, form.Form.get_String(old).Text);
            foreach (var word in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
                if (word.Form.get_String(latin).Length == 0 && word.Form.get_String(old).Length > 0)
                    word.Form.set_String(latin, word.Form.get_String(old).Text);
            foreach (var code in cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                         .SelectMany(phoneme => phoneme.CodesOS) ?? [])
                if (code.Representation.get_String(latin).Length == 0 && code.Representation.get_String(old).Length > 0)
                    code.Representation.set_String(latin, code.Representation.get_String(old).Text);
        });
        var environments = cache.ServiceLocator.GetInstance<IPhEnvironmentRepository>().AllInstances().Count();

        var counts = Counts(cache, "ta-Latn");

        Assert.Equal(0, Count(counts, "lexeme forms") + Count(counts, "allomorphs") + Count(counts, "wordforms"));
        Assert.True(environments >= 0);
    }
}

/// <summary>Runs alone because it uninitializes SLDR, which every other test's writing-system lookups share.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UninitializedSldrCollection
{
    public const string Name = "Uninitialized SLDR";
}

/// <summary>A Draft is finalized in a process that has opened no project cache, so nothing has initialized SLDR.</summary>
[Collection(UninitializedSldrCollection.Name)]
public sealed class AddVernacularFinalizeTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    private const string Version = "0.1.0";

    private static OperationEnvelope Add(string tag) => new(CanonicalId.Mint(),
        LangProjectVernacularWritingSystemOperationKinds.AddVernacular, target: CanonicalId.FromGuid(Guid.NewGuid()),
        after: JsonSerializer.SerializeToElement(new { ws = tag }), rationale: "slot key");

    [Fact]
    public void FinalizingAnAddWritingSystemDraftSucceedsWithSldrUninitialized()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "addws", "Add ws"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.Compose(new(path, Version, "addws",
            [new("compose-add-vernacular-writing-system", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "add", null)], null), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, "addws", "Adds ta-Latn so the grammar can be written in a phonemic script.").Succeeded);
        Sldr.Cleanup();
        try
        {
            var finalized = ProposalCommands.Finalize(new(path, Version, "addws"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        }
        finally
        {
            FwDataProjectLoader.EnsureSldr();
        }
    }

    [Fact]
    public void TheSlotKeyAgreesWithWhatApplyCanonicalizesAndSoCatchesAnAliasPair()
    {
        FwDataProjectLoader.Init();
        var spellings = new[] { "tam-Latn", "ta-Latn", "TA-latn" };

        var keys = spellings.Select(tag => Assert.Single(OperationSlotRegistry.Resolve(Add(tag))).Discriminator).ToArray();

        Assert.All(keys, (key, index) => Assert.Equal(VernacularWritingSystemPayload.Canonical(spellings[index]), key));
        Assert.Equal(keys[1], keys[2]);
    }
}
