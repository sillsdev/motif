using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Merging two entries makes their forms disjunctive allomorphs of one entry: Hermit Crab uses only the first that fits. The Dry Run
/// warns when a stem of the Baseline's parse uses both forms, and not for free variants or when no stem uses both.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MergeDisjunctiveWarningTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _category;

    public MergeDisjunctiveWarningTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        foreach (var phoneme in new[] { "a", "t" }) AddPhoneme(phoneme);
    }

    private void AddPhoneme(string representation) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var set = _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
            if (set is null)
            {
                set = _cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            }
            var phone = _cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phone);
            phone.CodesOS.Clear();
            var code = _cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
            phone.CodesOS.Add(code);
            code.Representation.set_String(_cache.DefaultVernWs, representation);
        });

    /// <summary>An environment the parser can read, so the loader keeps it.</summary>
    private CanonicalId Readable(string pattern)
    {
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            environment = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(pattern, _cache.DefaultVernWs);
        });
        return Id(environment);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private void Environment(CanonicalId form, CanonicalId environment) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor,
            () => ((IMoAffixAllomorph)Get<IMoForm>(_cache, form)).PhoneEnvRC.Add(Get<IPhEnvironment>(_cache, environment)));

    private static BaselineParsedWord Word(string word, params CanonicalId[] forms) => new(word, [new BaselineParsedReading(forms)]);

    private string[] Warnings(CanonicalId merged, CanonicalId into, BaselineParseUse? parse) =>
        ScratchDryRun.Of(_cache, Proposal(MergeLexicalEntriesComposer.Build(_cache, new(merged, into))), parse).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    private (CanonicalId Entry, CanonicalId Form) Suffix(string text, CanonicalId environment)
    {
        var (entry, _, form) = AddInflectionalPrefix(_cache, text, _category);
        Environment(form, environment);
        return (entry, form);
    }

    [Fact]
    public void AStemThatUsesBothFormsWarnsAndNamesTheStemAndWords()
    {
        var (first, firstForm) = Suffix("va", Readable("/ a _"));
        var (second, secondForm) = Suffix("ppa", Readable("/ t _"));
        var stem = AddStem(_cache, "kat", _category).Form;
        var other = AddStem(_cache, "mot", _category).Form;
        var parse = BaselineParseUse.Of([Word("katva", stem, firstForm), Word("katppa", stem, secondForm), Word("motva", other, firstForm)]);

        var warning = Assert.Single(Warnings(second, first, parse));

        Assert.Contains("'ppa' and 'va'", warning, StringComparison.Ordinal);
        Assert.Contains("1 stem(s)", warning, StringComparison.Ordinal);
        Assert.Contains("'kat' ('katppa' and 'katva')", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("mot", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void FreeVariantsWithIdenticalEnvironmentsDoNotWarnEvenWhenAStemUsesBoth()
    {
        var environment = Readable("/ a _");
        var (first, firstForm) = Suffix("va", environment);
        var (second, secondForm) = Suffix("ppa", environment);
        var stem = AddStem(_cache, "kat", _category).Form;
        var parse = BaselineParseUse.Of([Word("katva", stem, firstForm), Word("katppa", stem, secondForm)]);

        Assert.Empty(Warnings(second, first, parse));
    }

    [Fact]
    public void NoStemUsingBothFormsDoesNotWarn()
    {
        var (first, firstForm) = Suffix("va", Readable("/ a _"));
        var (second, secondForm) = Suffix("ppa", Readable("/ t _"));
        var stem = AddStem(_cache, "kat", _category).Form;
        var other = AddStem(_cache, "mot", _category).Form;
        var parse = BaselineParseUse.Of([Word("katva", stem, firstForm), Word("motppa", other, secondForm)]);

        Assert.Empty(Warnings(second, first, parse));
    }

    [Fact]
    public void AProjectWithoutABaselineParseSaysTheMergeWasNotChecked()
    {
        var (first, _) = Suffix("va", Readable("/ a _"));
        var (second, _) = Suffix("ppa", Readable("/ t _"));

        var warning = Assert.Single(Warnings(second, first, BaselineParseUse.None("The project has no Baseline parse yet.")));

        Assert.Contains("was not checked for disjunctive allomorphs: The project has no Baseline parse yet.", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void MoreThanFiveStemsAreCountedAndFiveAreNamed()
    {
        var (first, firstForm) = Suffix("va", Readable("/ a _"));
        var (second, secondForm) = Suffix("ppa", Readable("/ t _"));
        var words = new List<BaselineParsedWord>();
        foreach (var name in new[] { "ka", "ke", "ki", "ko", "ku", "ta", "te" })
        {
            var stem = AddStem(_cache, name, _category).Form;
            words.Add(Word(name + "va", stem, firstForm));
            words.Add(Word(name + "ppa", stem, secondForm));
        }

        var warning = Assert.Single(Warnings(second, first, BaselineParseUse.Of(words)));

        Assert.Contains("7 stem(s)", warning, StringComparison.Ordinal);
        Assert.Contains("and 2 more", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoStemEntriesEachUsedOnceAreNotOneStemUsingBothForms()
    {
        var first = AddStem(_cache, "kat", _category);
        var second = AddStem(_cache, "kata", _category);
        var (afterA, afterT) = (Readable("/ a _"), Readable("/ t _"));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            ((IMoStemAllomorph)Get<IMoForm>(_cache, first.Form)).PhoneEnvRC.Add(Get<IPhEnvironment>(_cache, afterA));
            ((IMoStemAllomorph)Get<IMoForm>(_cache, second.Form)).PhoneEnvRC.Add(Get<IPhEnvironment>(_cache, afterT));
        });
        var parse = BaselineParseUse.Of([Word("one", first.Form), Word("two", second.Form)]);

        Assert.Empty(Warnings(second.Entry, first.Entry, parse));
    }

    [Fact]
    public void WordsWithoutStoredReadingsAreCountedInTheDryRun()
    {
        var (first, firstForm) = Suffix("va", Readable("/ a _"));
        var (second, _) = Suffix("ppa", Readable("/ t _"));
        var stem = AddStem(_cache, "kat", _category).Form;

        var warning = Assert.Single(Warnings(second, first, BaselineParseUse.Of([Word("katva", stem, firstForm)], skipped: 3)));

        Assert.Contains("3 of them have no stored readings", warning, StringComparison.Ordinal);
    }
}
