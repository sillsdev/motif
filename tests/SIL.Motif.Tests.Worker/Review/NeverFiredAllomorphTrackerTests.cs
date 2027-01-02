using System.Collections.Immutable;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class NeverFiredAllomorphTrackerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-never-fired-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static ParseWordEvidence Word(params ParseAnalysis[] analyses) =>
        new("motif.parse.word.v1", 0, "tok", 1, false, false, false, analyses, []);

    private static ParseAnalysis AnalysisWithSignature(Guid allomorphGuid) =>
        new([new ParseMorph(null, null, null, null)])
        {
            Signature = new ReadingSignature([
                new ReadingMorpheme(null, null, ImmutableArray<string>.Empty, ReadingSenseStatus.Unresolved,
                    null, CanonicalId.FromGuid(allomorphGuid).Value, null, true, null,
                    ImmutableArray<ReadingFeatureValue>.Empty),
            ]),
        };

    private static ParseAnalysis AnalysisWithRawMorph(Guid allomorphGuid) =>
        new([new ParseMorph(allomorphGuid.ToString("D"), null, null, null)]);

    [Fact]
    public void ProposalWithoutAllomorphOrEnvironmentOpsProducesNoTracker()
    {
        var tracker = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), "lexical/lexSense/setGloss", target: CanonicalId.Mint()),
        ]);
        Assert.Null(tracker);
    }

    [Fact]
    public void TracksNeverFiredAndFiredAllomorphsViaSignatureAndRawMorphFallback()
    {
        var neverFiredId = CanonicalId.Mint();
        var firedBySigId = CanonicalId.Mint();
        var firedByRawId = CanonicalId.Mint();
        var deletedId = CanonicalId.Mint();
        var removedId = CanonicalId.Mint();

        var tracker = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: neverFiredId),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.CreateLexemeForm,
                entityId: firedBySigId),
            new OperationEnvelope(CanonicalId.Mint(), MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
                target: firedByRawId),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: deletedId),
            new OperationEnvelope(CanonicalId.Mint(), AlternateFormRetirementOperationKinds.DeleteAlternateForm,
                entityId: deletedId),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: removedId),
            new OperationEnvelope(CanonicalId.Mint(), AlternateFormRemoveOperationKinds.Remove,
                target: CanonicalId.Mint(),
                after: JsonSerializer.SerializeToElement(new { form = removedId.Value })),
        ]);

        Assert.NotNull(tracker);
        tracker!.Observe(Completion.Complete, unsegmented: false,
            Word(AnalysisWithSignature(firedBySigId.ToGuid())));
        tracker.Observe(Completion.Complete, unsegmented: false,
            Word(AnalysisWithRawMorph(firedByRawId.ToGuid())));

        var summary = tracker.Build(cache: null);
        Assert.NotNull(summary);
        Assert.Equal(3, summary!.TrackedCount);
        Assert.Equal(1, summary.NeverFiredCount);
        Assert.Equal(2, summary.ParsedWords);
        Assert.False(summary.Incomplete);
        Assert.Equal(neverFiredId.Value, Assert.Single(summary.NeverFired).AllomorphId);
    }

    [Fact]
    public void MarksIncompleteOnUnfinishedWordOrMissingMorphIdentity()
    {
        var alloId = CanonicalId.Mint();
        var tracker = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), MoFormFormOperationKinds.SetForm, target: alloId),
        ])!;

        tracker.Observe(Completion.Stopped, unsegmented: false, after: null);
        tracker.Observe(Completion.Complete, unsegmented: false, Word(new ParseAnalysis([])));

        var summary = tracker.Build(cache: null)!;
        Assert.True(summary.Incomplete);
        Assert.Equal(1, summary.NeverFiredCount);
        Assert.Equal(1, summary.ParsedWords);
    }

    [Fact]
    public void ResolvesDisplayNamesAndEditedEnvironmentsAndSkipsDoNotUseForParsing()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        var ws = cache.DefaultVernWs;
        var envGuid = Guid.Empty;
        var activeFormGuid = Guid.Empty;
        var skippedFormGuid = Guid.Empty;

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
            env.StringRepresentation = TsStringUtils.MakeString("/ w _ po #", ws);
            envGuid = env.Guid;

            var activeEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var lex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            activeEntry.LexemeFormOA = lex;
            lex.Form.set_String(ws, TsStringUtils.MakeString("ka", ws));
            var alt = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            activeEntry.AlternateFormsOS.Add(alt);
            alt.Form.set_String(ws, TsStringUtils.MakeString("ga", ws));
            alt.PhoneEnvRC.Add(env);
            activeFormGuid = alt.Guid;

            var skippedEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            skippedEntry.DoNotUseForParsing = true;
            var skippedLex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            skippedEntry.LexemeFormOA = skippedLex;
            skippedLex.Form.set_String(ws, TsStringUtils.MakeString("zz", ws));
            skippedLex.PhoneEnvRC.Add(env);
            skippedFormGuid = skippedLex.Guid;
        });

        var tracker = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), PhEnvironmentStringRepresentationOperationKinds.Set,
                target: CanonicalId.FromGuid(envGuid)),
        ])!;

        var summary = tracker.Build(cache);
        Assert.NotNull(summary);
        Assert.Equal(1, summary!.TrackedCount);
        Assert.Equal(1, summary.NeverFiredCount);
        var item = Assert.Single(summary.NeverFired);
        Assert.Equal(CanonicalId.FromGuid(activeFormGuid).Value, item.AllomorphId);
        Assert.NotEqual(CanonicalId.FromGuid(skippedFormGuid).Value, item.AllomorphId);
        Assert.Equal("ga", item.Form);
        Assert.Equal("ka", item.EntryHeadword);
        Assert.Equal(["/ w _ po #"], item.Environments);

        var line = ShortPageLines.NeverFiredAllomorphsLine(summary);
        Assert.NotNull(line);
        Assert.Contains("'ga' on 'ka' [/ w _ po #]", line, StringComparison.Ordinal);
        Assert.Contains("HermitCrab and PanGloss check environments across morpheme boundaries", line, StringComparison.Ordinal);

        var newAlloId = CanonicalId.Mint();
        var fallbackTracker = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: newAlloId),
        ])!;
        Assert.Null(fallbackTracker.Build(cache, isCandidateCache: true));
        var fallbackSummary = fallbackTracker.Build(cache, isCandidateCache: false);
        Assert.NotNull(fallbackSummary);
        Assert.Equal(newAlloId.Value, Assert.Single(fallbackSummary!.NeverFired).AllomorphId);
    }

    [Fact]
    public void FormattingLineIsNullWhenAllFiredAndTruncatesPastThree()
    {
        var allFired = new NeverFiredAllomorphsSummary(2, 0, 5, []);
        Assert.Null(ShortPageLines.NeverFiredAllomorphsLine(allFired));

        var many = Enumerable.Range(1, 5)
            .Select(i => new NeverFiredAllomorph($"lcm:{i:D32}", $"f{i}", $"e{i}", []))
            .ToArray();
        var line = ShortPageLines.NeverFiredAllomorphsLine(new NeverFiredAllomorphsSummary(5, 5, 12, many));
        Assert.NotNull(line);
        Assert.Contains("5 of 5", line, StringComparison.Ordinal);
        Assert.Contains("(+2 more)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("morpheme boundaries", line, StringComparison.Ordinal);
    }
}
