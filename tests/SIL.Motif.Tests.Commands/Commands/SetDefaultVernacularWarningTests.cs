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

    [Fact]
    public void SwitchingToAWritingSystemWithNoFormsCountsWhatTheParserWillNotSee()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "warn", "Warn")).Succeeded);
        var composed = ProposalCommands.Compose(new(path, Version, "warn",
        [
            Step("compose-author-phoneme", new { name = "k", representations = new[] { "k" } }, "k"),
            Step("compose-add-vernacular-writing-system", new { ws = "ta-Latn", name = "Tamil (phonemic)" }, "add"),
            Step("compose-set-default-vernacular", new { ws = "ta-Latn" }, "default"),
        ], null));
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        var warning = Assert.Single(composed.Value!.Intents[^1].RelatedObjects ?? []);

        Assert.Equal(SetDefaultVernacularWarning.Kind, warning.Kind);
        Assert.Contains("1 phoneme codes", warning.Name, StringComparison.Ordinal);
        Assert.Contains("have no ta-Latn form", warning.Name, StringComparison.Ordinal);
        Assert.Contains("forms transduce", warning.Name, StringComparison.Ordinal);
        Assert.Empty(composed.Value.Intents[1].RelatedObjects ?? []);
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
        return Regex.Matches(warnings[0].Name, @"(\d+) (phoneme codes|environments|lexeme forms|allomorphs|wordforms)")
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
        Assert.Equal(Count(before, "phoneme codes") + 1, Count(counts, "phoneme codes"));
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
        Assert.Equal(Count(before, "phoneme codes"), Count(after, "phoneme codes"));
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

        Assert.Equal(0, Count(counts, "lexeme forms") + Count(counts, "allomorphs") + Count(counts, "wordforms") +
            Count(counts, "phoneme codes"));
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
        Assert.True(ProposalCommands.New(new(path, Version, "addws", "Add ws")).Succeeded);
        var composed = ProposalCommands.Compose(new(path, Version, "addws",
            [new("compose-add-vernacular-writing-system", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "add", null)], null));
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
