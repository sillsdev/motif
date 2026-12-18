using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// FieldWorks holds a phoneme in three kinds of place: a segment natural class (<c>PhNCSegments.Segments</c>), a simple segment
/// context (<c>PhSimpleContextSeg.FeatureStructure</c>, which is a rule's input, output or environment and an affix process's input
/// part) and an inserted-phonemes step (<c>MoInsertPhones.Content</c>, an ordered sequence). A merge repoints every one, whichever
/// place or position in a step the source holds.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class MergePhonemeEveryPositionTests(PristineProjectFixture pristine)
{
    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);

    private static IPhPhoneme Phoneme(LcmCache cache, string name) =>
        (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(SoundSystemComposerTests.Compose(cache, [],
            () => AuthorPhonemeComposer.Build(cache, new(name, [name]))).ToGuid());

    private static IPartOfSpeech Category(LcmCache cache)
    {
        IPartOfSpeech category = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
            category.Name.set_String(cache.DefaultAnalWs, "Synthetic category");
        });
        return category;
    }

    // The composer writes one phoneme per inserted-phonemes step; the rest of each step is added after it.
    private static IMoInsertPhones[] Process(LcmCache cache, IPhPhoneme input, params IPhPhoneme[][] steps)
    {
        var intent = new AuthorAffixProcessIntent(CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphInfix), "AFX",
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs), new(LexicalEntryMsaKind.Unclassified, Id(Category(cache))),
            [new("c", Phoneme: Id(input)), new("rest", Remaining: true)],
            [new(Copy: "c"), .. steps.Select(step => new AffixProcessOutputStep(Insert: [Id(step[0])])), new(Copy: "rest")],
            "Synthetic process");
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0", ["grammar"] = "1.0", ["lists"] = "1.0" },
            CanonicalId.Mint(), null, AuthorAffixProcessComposer.Build(cache, intent));
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "merge-phoneme-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var created = proposal.Operations.Single(operation => operation.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm).EntityId!.Value;
        var process = (IMoAffixProcess)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(created.ToGuid());
        var inserts = process.OutputOS.OfType<IMoInsertPhones>().ToArray();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var (insert, step) in inserts.Zip(steps))
                foreach (var phoneme in step.Skip(1))
                    insert.ContentRS.Add(phoneme);
        });
        return inserts;
    }

    private static Guid[] Content(IMoInsertPhones insert) => insert.ContentRS.Select(item => item.Guid).ToArray();

    public static TheoryData<int> SourcePositions => new() { 0, 1, 2 };

    [Theory]
    [MemberData(nameof(SourcePositions))]
    public void AnInsertStepKeepsItsOrderWhicheverPositionTheSourceHolds(int position)
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var b = Phoneme(cache, "b");
        var others = new[] { a, b };
        var insert = Process(cache, a, others.Take(position).Append(source).Concat(others.Skip(position)).ToArray()).Single();
        var expected = Content(insert).Select(guid => guid == source.Guid ? target.Guid : guid).ToArray();

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        Assert.Equal(expected, Content(insert));
        Assert.Equal(position, insert.ContentRS.IndexOf(target));
    }

    [Fact]
    public void AnInsertStepThatHoldsOnlyTheSourceNamesTheTarget()
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var insert = Process(cache, Phoneme(cache, "a"), [source]).Single();

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        Assert.Equal([target.Guid], Content(insert));
    }

    [Theory]
    [MemberData(nameof(SourcePositions))]
    public void AnInsertStepThatAlreadyHoldsTheTargetIsRefusedAtEveryPosition(int position)
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var others = new[] { a, target };
        Process(cache, a, others.Take(position).Append(source).Concat(others.Skip(position)).ToArray());

        var message = Assert.Throws<InvalidOperationException>(
            () => MergePhonemeComposer.Build(cache, new(Id(source), Id(target)))).Message;

        Assert.StartsWith(MergePhonemeComposer.InsertTwice, message);
    }

    [Fact]
    public void EveryPlaceTheSourceIsHeldNamesTheTargetAfterTheMerge()
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var b = Phoneme(cache, "b");
        var naturalClass = SoundSystemComposerTests.Compose(cache, [],
            () => AuthorNaturalClassComposer.Build(cache, new("Vowels", "V", [Id(a), Id(source)])));
        var ruleOperations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("o rule",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(source))], [new(Phoneme: Id(source))],
            [new(Phoneme: Id(source))], [new(Phoneme: Id(source))]));
        SoundSystemComposerTests.Execute(cache, ruleOperations);
        var steps = Process(cache, source, [source, a, b], [a, source, b], [a, b, source]);
        var (first, middle, last) = (steps[0], steps[1], steps[2]);
        var process = (IMoAffixProcess)first.Owner;
        var sourceGuid = source.Guid;

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.False(repository.TryGetObject(sourceGuid, out _));
        Assert.Contains(target, ((IPhNCSegments)repository.GetObject(naturalClass.ToGuid())).SegmentsRC);
        var rule = Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhRegularRule>());
        var contexts = rule.StrucDescOS.Concat(rule.RightHandSidesOS.SelectMany(rhs => new IPhPhonContext?[] { rhs.LeftContextOA, rhs.RightContextOA }
            .OfType<IPhPhonContext>())).Concat(rule.RightHandSidesOS.SelectMany(rhs => rhs.StrucChangeOS)).OfType<IPhSimpleContextSeg>().ToArray();
        Assert.True(contexts.Length >= 3, "input, left and right environment");
        Assert.All(contexts, context => Assert.Equal(target, context.FeatureStructureRA));
        Assert.Equal(target, ((IPhSimpleContextSeg)process.InputOS[0]).FeatureStructureRA);
        Assert.Equal([target.Guid, a.Guid, b.Guid], Content(first));
        Assert.Equal([a.Guid, target.Guid, b.Guid], Content(middle));
        Assert.Equal([a.Guid, b.Guid, target.Guid], Content(last));
    }

    [Fact]
    public void SeveralMergesOneAfterAnotherEachRepointThePositionTheyHold()
    {
        using var cache = pristine.NewScratch();
        var t1 = Phoneme(cache, "u");
        var t2 = Phoneme(cache, "i");
        var t3 = Phoneme(cache, "e");
        var s1 = Phoneme(cache, "o");
        var s2 = Phoneme(cache, "y");
        var s3 = Phoneme(cache, "w");
        var insert = Process(cache, Phoneme(cache, "a"), [s1, s2, s3]).Single();

        foreach (var (source, target) in new[] { (s1, t1), (s2, t2), (s3, t3) })
            SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        Assert.Equal([t1.Guid, t2.Guid, t3.Guid], Content(insert));
    }
    [Fact]
    public void AnInsertStepThatHoldsTheSourceTwiceIsRefusedAsUnsupported()
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var insert = Process(cache, a, [a, source]).Single();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => insert.ContentRS.Add(source));

        var message = Assert.Throws<InvalidOperationException>(
            () => MergePhonemeComposer.Build(cache, new(Id(source), Id(target)))).Message;

        Assert.StartsWith(MergePhonemeComposer.Unsupported, message);
        Assert.Contains("more than once", message);
    }

    private static OperationEnvelope Replace(LcmCache cache, IPhPhoneme source, IPhPhoneme target) =>
        MergePhonemeComposer.Build(cache, new(Id(source), Id(target)))
            .Single(operation => operation.Kind == MoInsertPhonesReplaceOperationKinds.ReplaceRefContent);

    private static void Apply(LcmCache cache, OperationEnvelope operation) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationHandlerRegistry.Resolve(operation.Kind, "replace handler test").ApplyAndCaptureEffect(cache, operation, []));

    [Fact]
    public void TheReplaceHandlerRefusesAStepThatNoLongerHoldsTheMember()
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var b = Phoneme(cache, "b");
        var insert = Process(cache, a, [a, source, b]).Single();
        var replace = Replace(cache, source, target);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => insert.ContentRS.Remove(source));

        var message = Assert.Throws<InvalidOperationException>(() => Apply(cache, replace)).Message;

        Assert.Contains("no longer holds", message);
        Assert.Equal([a.Guid, b.Guid], Content(insert));
    }

    [Fact]
    public void TheReplaceHandlerRefusesAStepThatAlreadyHoldsTheReplacement()
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var insert = Process(cache, a, [source, a]).Single();
        var replace = Replace(cache, source, target);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => insert.ContentRS.Add(target));

        var message = Assert.Throws<InvalidOperationException>(() => Apply(cache, replace)).Message;

        Assert.Contains("twice", message);
        Assert.Equal([source.Guid, a.Guid, target.Guid], Content(insert));
    }

    [Fact]
    public void AReplacementOfAPhonemeWithItselfIsRefusedWhenParsed()
    {
        var phoneme = CanonicalId.Mint().Value;
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { member = phoneme, with = phoneme }));

        var message = Assert.Throws<ContractParseException>(() => MoInsertPhonesReplacePayload.Parse(payload.RootElement)).Message;

        Assert.Contains("replace nothing", message);
    }

    [Fact]
    public void TheMergeTakesEveryOperationIdFromTheInjectedMint()
    {
        using var cache = pristine.NewScratch();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        Process(cache, a, [a, source]);
        var minted = new List<CanonicalId>();
        Func<CanonicalId> Mint()
        {
            var next = 0;
            return () =>
            {
                var id = CanonicalId.FromGuid(new Guid(++next, 849, 0, new byte[8]));
                minted.Add(id);
                return id;
            };
        }

        var first = MergePhonemeComposer.Build(cache, new(Id(source), Id(target)), Mint());
        var firstMinted = minted.ToArray();
        minted.Clear();
        var second = MergePhonemeComposer.Build(cache, new(Id(source), Id(target)), Mint());

        Assert.Contains(first, operation => operation.Kind == MoInsertPhonesReplaceOperationKinds.ReplaceRefContent);
        Assert.All(first, operation => Assert.Contains(operation.OperationId, firstMinted));
        Assert.Equal(first.Select(operation => operation.OperationId), second.Select(operation => operation.OperationId));
    }
}
