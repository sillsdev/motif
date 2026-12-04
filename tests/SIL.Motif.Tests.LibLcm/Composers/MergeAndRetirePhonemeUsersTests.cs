using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// A sign vowel and its independent vowel are two phonemes with codes in two writing systems, one natural class, one rule and
/// environments that write the codes. Merging the sign into the vowel keeps every one of those valid; retiring a phoneme needs
/// that nothing uses it.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class MergeAndRetirePhonemeUsersTests(PristineProjectFixture pristine) : IDisposable
{
    private const string SignScript = "ா";
    private const string VowelScript = "ஆ";
    private const string Pulli = "்";
    private readonly List<LcmCache> _caches = [];

    public void Dispose()
    {
        foreach (var cache in _caches.Where(cache => !cache.IsDisposed)) cache.Dispose();
    }

    private sealed record Fixture(LcmCache Cache, int Script, int Latin, IPhPhoneme Sign, IPhPhoneme Vowel, IPhPhoneme K,
        IPhPhoneme PulliPhoneme, IPhNCSegments Class, IPhSegmentRule Rule, IPhEnvironment SignEnvironment, IPhEnvironment PulliEnvironment);

    private Fixture Project()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var script = cache.DefaultVernWs;
        var add = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", null)));
        ProposalApplier.Apply(cache, add, ScratchDryRun.Of(cache, add).Anchor, "motif-tests");
        var latin = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        var services = cache.ServiceLocator;
        IPhPhoneme Make(IPhPhonemeSet set, string name, string scriptCode, string? latinCode)
        {
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            phoneme.Name.set_String(script, TsStringUtils.MakeString(name, script));
            var code = phoneme.CodesOS.FirstOrDefault() ?? services.GetInstance<IPhCodeFactory>().Create();
            if (code.Owner is null) phoneme.CodesOS.Add(code);
            code.Representation.set_String(script, TsStringUtils.MakeString(scriptCode, script));
            if (latinCode is not null) code.Representation.set_String(latin, TsStringUtils.MakeString(latinCode, latin));
            return phoneme;
        }
        IPhPhoneme sign = null!, vowel = null!, k = null!, pulli = null!;
        IPhNCSegments naturalClass = null!;
        IPhEnvironment signEnvironment = null!, pulliEnvironment = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            if (data.PhonemeSetsOS.Count == 0) data.PhonemeSetsOS.Add(services.GetInstance<IPhPhonemeSetFactory>().Create());
            var set = data.PhonemeSetsOS[0];
            vowel = Make(set, "vowel aa", VowelScript, "ā");
            sign = Make(set, "sign aa", SignScript, "ā");
            k = Make(set, "k", "க", "k");
            pulli = Make(set, "pulli", Pulli, null);
            naturalClass = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(naturalClass);
            naturalClass.Abbreviation.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("V", cache.DefaultAnalWs));
            naturalClass.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Vowels", cache.DefaultAnalWs));
            naturalClass.SegmentsRC.Add(sign);
            signEnvironment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(signEnvironment);
            signEnvironment.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("after sign", cache.DefaultAnalWs));
            signEnvironment.StringRepresentation = TsStringUtils.MakeString($"/ க {SignScript} _ #", script);
            pulliEnvironment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(pulliEnvironment);
            pulliEnvironment.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("before pulli", cache.DefaultAnalWs));
            pulliEnvironment.StringRepresentation = TsStringUtils.MakeString($"/ _ {Pulli}", script);
        });
        var rule = ComposeRule(cache, sign, k);
        return new(cache, script, latin, sign, vowel, k, pulli, naturalClass, rule, signEnvironment, pulliEnvironment);
    }

    private static IPhSegmentRule ComposeRule(LcmCache cache, IPhPhoneme input, IPhPhoneme output)
    {
        var operations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("sign becomes k",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(input))], [new(Phoneme: Id(output))],
            [new(Phoneme: Id(output))], [new(Phoneme: Id(output))]));
        SoundSystemComposerTests.Execute(cache, operations);
        return cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().Single();
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);

    private static string[] Codes(IPhPhoneme phoneme, int ws) =>
        phoneme.CodesOS.Select(code => code.Representation.get_String(ws)?.Text ?? string.Empty).ToArray();

    [Fact]
    public void MergingAUsedSignPhonemeIntoItsVowelMovesTheCodesRepointsTheUsersAndDropsTheDuplicate()
    {
        var f = Project();
        var cache = f.Cache;
        var phonemeCount = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Count;
        var signId = f.Sign.Guid;

        var users = MergePhonemeComposer.ReadAffectedUsers(cache, new(Id(f.Sign), Id(f.Vowel)));
        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));

        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(signId, out _));
        Assert.Equal(phonemeCount - 1, cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Count);
        Assert.Equal([VowelScript, SignScript], Codes(f.Vowel, f.Script));
        Assert.Equal(["ā", string.Empty], Codes(f.Vowel, f.Latin));
        Assert.Equal(f.Vowel, Assert.Single(f.Class.SegmentsRC));
        var contexts = f.Rule.StrucDescOS.OfType<IPhSimpleContextSeg>().ToArray();
        Assert.Contains(contexts, context => context.FeatureStructureRA == f.Vowel);
        Assert.DoesNotContain(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC, p => p.Guid == signId);
        Assert.Contains(users, item => item.Kind == "natural-class" && item.Id == Id(f.Class).Value);
        Assert.Contains(users, item => item.Kind == "rule" && item.Id == Id(f.Rule).Value);
        Assert.Contains(users, item => item.Kind == MergePhonemeComposer.CodesDroppedKind
            && item.Where!.Contains("ta-Latn: " + "\u0101".Normalize(System.Text.NormalizationForm.FormD)));
        Assert.Contains(users, item => item.Kind == MergePhonemeComposer.CodesMovedKind
            && item.Where!.Contains($"{cache.WritingSystemFactory.GetStrFromWs(f.Script)}: {SignScript}"));
    }

    [Fact]
    public void TheEnvironmentTextStaysAndEveryCodeInItResolvesToItsOwningPhoneme()
    {
        var f = Project();
        var cache = f.Cache;
        var before = f.SignEnvironment.StringRepresentation.Text;

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));

        Assert.Equal(before, f.SignEnvironment.StringRepresentation.Text);
        var index = PhonemeEnvironmentSegmenter.Index(cache, f.Script, f.Script);
        var segmented = PhonemeEnvironmentSegmenter.Segment(cache, before, index);
        Assert.Null(segmented.Error);
        Assert.Equal([f.K, f.Vowel], segmented.Left.Where(piece => piece.Kind == "phoneme").Select(piece => piece.Phoneme));
    }

    [Fact]
    public void MergingAPhonemeIntoItselfIsRefused()
    {
        var f = Project();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            MergePhonemeComposer.Build(f.Cache, new(Id(f.Sign), Id(f.Sign))));

        Assert.StartsWith(MergePhonemeComposer.Same, refusal.Message);
    }

    [Fact]
    public void RetiringAnUnusedPhonemeRemovesIt()
    {
        var f = Project();
        var cache = f.Cache;
        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment));
        var pulliId = f.PulliPhoneme.Guid;

        SoundSystemComposerTests.Execute(cache, RetirePhonemeComposer.Build(cache, new(Id(f.PulliPhoneme))));

        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(pulliId, out _));
    }

    [Fact]
    public void RetiringAUsedPhonemeIsRefusedAndListsEveryUser()
    {
        var f = Project();

        var refusal = Assert.Throws<InvalidOperationException>(() => RetirePhonemeComposer.Build(f.Cache, new(Id(f.Sign))));

        Assert.StartsWith(RetirePhonemeComposer.InUse, refusal.Message);
        Assert.Contains($"natural-class {Id(f.Class).Value} Vowels", refusal.Message);
        Assert.Contains($"rule {Id(f.Rule).Value} sign becomes k", refusal.Message);
        Assert.Contains($"environment {Id(f.SignEnvironment).Value} after sign", refusal.Message);
    }

    [Fact]
    public void ACodeThatOnlyAnEnvironmentStringWritesStillBlocksTheRetire()
    {
        var f = Project();

        var refusal = Assert.Throws<InvalidOperationException>(() => RetirePhonemeComposer.Build(f.Cache, new(Id(f.PulliPhoneme))));

        Assert.StartsWith(RetirePhonemeComposer.InUse, refusal.Message);
        Assert.Contains($"environment {Id(f.PulliEnvironment).Value} before pulli", refusal.Message);
        Assert.DoesNotContain("natural-class", refusal.Message);
    }

    [Fact]
    public void DropReferencesStagesEachRemovalAsAVisibleOperationAndThenRetires()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment));
        var rule = AddRule(cache, "k after sign", input: f.K, output: f.K, left: [f.Sign, f.K], right: [f.K]);
        var signId = f.Sign.Guid;

        var operations = RetirePhonemeComposer.Build(cache, new(Id(f.Sign), DropReferences: true));

        Assert.Contains(operations, op => op.Kind == "grammar/phNCSegments/removeRefSegments" && op.Target == Id(f.Class));
        Assert.Contains(operations, op => op.Kind == "grammar/phEnvironment/setStringRepresentation" && op.Target == Id(f.SignEnvironment));
        Assert.Contains(operations, op => op.Kind == "grammar/phSegmentRule/deleteContexts");
        Assert.Equal("grammar/phPhonemeSet/deletePhonemes", operations[^1].Kind);
        SoundSystemComposerTests.Execute(cache, operations);

        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(signId, out _));
        Assert.Empty(f.Class.SegmentsRC);
        Assert.Equal("/ க _ #".Normalize(System.Text.NormalizationForm.FormD), f.SignEnvironment.StringRepresentation.Text);
        var read = PhonologicalRuleReader.Read(rule)!;
        Assert.Equal([Id(f.K)], read.Left.Select(context => context.Phoneme!.Value));
    }

    [Fact]
    public void DropReferencesRefusesAndNamesARuleWhoseInputWouldBeEmptyAndStagesNothing()
    {
        var f = Project();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            RetirePhonemeComposer.Build(f.Cache, new(Id(f.Sign), DropReferences: true)));

        Assert.StartsWith(RetirePhonemeComposer.DropRefused, refusal.Message);
        Assert.Contains($"rule {Id(f.Rule).Value} sign becomes k", refusal.Message);
        Assert.Contains("input", refusal.Message);
        Assert.Contains("Next:", refusal.Message);
    }

    [Fact]
    public void DropReferencesRefusesAnEnvironmentWhoseSideWouldHoldOnlyBoundaries()
    {
        var f = Project();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            RetirePhonemeComposer.Build(f.Cache, new(Id(f.PulliPhoneme), DropReferences: true)));

        Assert.StartsWith(RetirePhonemeComposer.DropRefused, refusal.Message);
        Assert.Contains($"environment {Id(f.PulliEnvironment).Value} before pulli", refusal.Message);
        Assert.Contains("right side", refusal.Message);
    }

    private static IPhSegmentRule AddRule(LcmCache cache, string name, IPhPhoneme input, IPhPhoneme output,
        IReadOnlyList<IPhPhoneme> left, IReadOnlyList<IPhPhoneme> right)
    {
        var operations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent(name,
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(input))], [new(Phoneme: Id(output))],
            left.Select(item => new EnvironmentContext(Phoneme: Id(item))).ToArray(),
            right.Select(item => new EnvironmentContext(Phoneme: Id(item))).ToArray()));
        SoundSystemComposerTests.Execute(cache, operations);
        return cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().Single(rule => rule.Name.BestAnalysisAlternative.Text == name);
    }

    [Fact]
    public void TheRetireIntentParserIsClosed()
    {
        var phoneme = CanonicalId.Mint();
        Assert.Equal(new RetirePhonemeIntent(phoneme), RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}"}""").RootElement));
        Assert.Equal(new RetirePhonemeIntent(phoneme, true), RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}","dropReferences":true}""").RootElement));
        Assert.Throws<ContractParseException>(() => RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}","dropReferences":"yes"}""").RootElement));
        Assert.Throws<ContractParseException>(() => RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}","force":true}""").RootElement));
        Assert.Throws<ContractParseException>(() => RetirePhonemeIntentParser.Parse(JsonDocument.Parse("{}").RootElement));
    }
}
