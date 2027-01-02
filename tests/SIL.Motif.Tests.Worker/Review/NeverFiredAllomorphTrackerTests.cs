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
using SIL.Motif.Host;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class NeverFiredAllomorphTrackerTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-never-fired-");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; Windows handles may still be releasing.
        }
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
        var entryId = CanonicalId.Mint();
        var neverFiredId = CanonicalId.Mint();
        var firedBySigId = CanonicalId.Mint();
        var firedByRawId = CanonicalId.Mint();
        var deletedId = CanonicalId.Mint();
        var removedId = CanonicalId.Mint();
        var deletedProcessId = CanonicalId.Mint();

        var tracker = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: neverFiredId),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.CreateLexemeForm,
                entityId: firedBySigId, target: entryId),
            new OperationEnvelope(CanonicalId.Mint(), MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
                target: firedByRawId),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: deletedId, target: entryId),
            new OperationEnvelope(CanonicalId.Mint(), AlternateFormRetirementOperationKinds.DeleteAlternateForm,
                target: entryId,
                after: JsonSerializer.SerializeToElement(new { forms = new[] { deletedId.Value } })),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: removedId, target: entryId),
            new OperationEnvelope(CanonicalId.Mint(), AlternateFormRemoveOperationKinds.Remove,
                target: entryId,
                after: JsonSerializer.SerializeToElement(new { form = removedId.Value })),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
                entityId: deletedProcessId, target: entryId),
            new OperationEnvelope(CanonicalId.Mint(), AffixProcessDeleteOperationKinds.Delete,
                target: deletedProcessId),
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
    public void MarksIncompleteOnUnfinishedWordOrMissingOrUnparseableMorphIdentity()
    {
        var alloId = CanonicalId.Mint();
        var emptyBoth = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), MoFormFormOperationKinds.SetForm, target: alloId),
        ])!;
        emptyBoth.Observe(Completion.Stopped, unsegmented: false, after: null);
        emptyBoth.Observe(Completion.Complete, unsegmented: false, Word(new ParseAnalysis([])));
        var emptySummary = emptyBoth.Build(cache: null)!;
        Assert.True(emptySummary.Incomplete);
        Assert.Equal(1, emptySummary.NeverFiredCount);
        Assert.Equal(1, emptySummary.ParsedWords);

        var sigEmptyMorphsFallback = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), MoFormFormOperationKinds.SetForm, target: alloId),
        ])!;
        sigEmptyMorphsFallback.Observe(Completion.Complete, unsegmented: false, Word(
            new ParseAnalysis([new ParseMorph(alloId.ToGuid().ToString("D"), null, null, null)])
            {
                Signature = new ReadingSignature([]),
            }));
        var fallbackSummary = sigEmptyMorphsFallback.Build(cache: null)!;
        Assert.False(fallbackSummary.Incomplete);
        Assert.Equal(0, fallbackSummary.NeverFiredCount);

        var nullSigAlloId = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), MoFormFormOperationKinds.SetForm, target: alloId),
        ])!;
        nullSigAlloId.Observe(Completion.Complete, unsegmented: false, Word(
            new ParseAnalysis([new ParseMorph(null, null, null, null)])
            {
                Signature = new ReadingSignature([
                    new ReadingMorpheme(null, null, ImmutableArray<string>.Empty, ReadingSenseStatus.Unresolved,
                        null, null, null, true, null, ImmutableArray<ReadingFeatureValue>.Empty),
                ]),
            }));
        Assert.True(nullSigAlloId.Build(cache: null)!.Incomplete);

        var badRawMorph = NeverFiredAllomorphTracker.ForProposal([
            new OperationEnvelope(CanonicalId.Mint(), MoFormFormOperationKinds.SetForm, target: alloId),
        ])!;
        badRawMorph.Observe(Completion.Complete, unsegmented: false, Word(
            new ParseAnalysis([new ParseMorph("not-a-guid", null, null, null)])));
        Assert.True(badRawMorph.Build(cache: null)!.Incomplete);
    }

    [Fact]
    public void ResolvesDisplayNamesEditedEnvironmentsSkipsDoNotUseForParsingAndBaselineDeletes()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        var ws = cache.DefaultVernWs;
        var envGuid = Guid.Empty;
        var activeEntryGuid = Guid.Empty;
        var activeLexGuid = Guid.Empty;
        var activeAltGuid = Guid.Empty;
        var retiredAltGuid = Guid.Empty;
        var skippedFormGuid = Guid.Empty;
        var deletedLexEntryGuid = Guid.Empty;
        var recreatedLexEntryGuid = Guid.Empty;
        var recreatedLexGuid = Guid.Empty;

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
            env.StringRepresentation = TsStringUtils.MakeString("/ w _ po #", ws);
            envGuid = env.Guid;

            var activeEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            activeEntryGuid = activeEntry.Guid;
            var lex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            activeEntry.LexemeFormOA = lex;
            lex.Form.set_String(ws, TsStringUtils.MakeString("ka", ws));
            activeLexGuid = lex.Guid;
            var alt = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            activeEntry.AlternateFormsOS.Add(alt);
            alt.Form.set_String(ws, TsStringUtils.MakeString("ga", ws));
            alt.PhoneEnvRC.Add(env);
            activeAltGuid = alt.Guid;
            var retiredAlt = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            activeEntry.AlternateFormsOS.Add(retiredAlt);
            retiredAlt.Form.set_String(ws, TsStringUtils.MakeString("ra", ws));
            retiredAlt.PhoneEnvRC.Add(env);
            retiredAltGuid = retiredAlt.Guid;

            var deletedLexEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            deletedLexEntryGuid = deletedLexEntry.Guid;
            var deletedLex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            deletedLexEntry.LexemeFormOA = deletedLex;
            deletedLex.Form.set_String(ws, TsStringUtils.MakeString("da", ws));
            deletedLex.PhoneEnvRC.Add(env);

            var recreatedEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            recreatedLexEntryGuid = recreatedEntry.Guid;
            var oldRecreatedLex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            recreatedEntry.LexemeFormOA = oldRecreatedLex;
            oldRecreatedLex.Form.set_String(ws, TsStringUtils.MakeString("pa", ws));
            oldRecreatedLex.PhoneEnvRC.Add(env);
            recreatedLexGuid = oldRecreatedLex.Guid;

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
            new OperationEnvelope(CanonicalId.Mint(), AlternateFormRetirementOperationKinds.DeleteAlternateForm,
                target: CanonicalId.FromGuid(activeEntryGuid),
                after: JsonSerializer.SerializeToElement(new { forms = new[] { CanonicalId.FromGuid(retiredAltGuid).Value } })),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.DeleteLexemeForm,
                target: CanonicalId.FromGuid(deletedLexEntryGuid),
                after: JsonSerializer.SerializeToElement(new { })),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.DeleteLexemeForm,
                target: CanonicalId.FromGuid(recreatedLexEntryGuid),
                after: JsonSerializer.SerializeToElement(new { })),
            new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.CreateLexemeForm,
                target: CanonicalId.FromGuid(recreatedLexEntryGuid),
                entityId: CanonicalId.FromGuid(recreatedLexGuid)),
        ])!;
        tracker.Observe(Completion.Complete, unsegmented: false, Word(AnalysisWithSignature(activeLexGuid)));

        var summary = tracker.Build(cache, isCandidateCache: false);
        Assert.NotNull(summary);
        Assert.Equal(2, summary!.TrackedCount);
        Assert.Equal(2, summary.NeverFiredCount);
        Assert.Contains(summary.NeverFired, item => item.AllomorphId == CanonicalId.FromGuid(activeAltGuid).Value);
        Assert.Contains(summary.NeverFired, item => item.AllomorphId == CanonicalId.FromGuid(recreatedLexGuid).Value);
        Assert.DoesNotContain(summary.NeverFired, item => item.AllomorphId == CanonicalId.FromGuid(retiredAltGuid).Value);
        Assert.DoesNotContain(summary.NeverFired, item => item.AllomorphId == CanonicalId.FromGuid(skippedFormGuid).Value);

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
    public void FormattingLineIsNullWhenAllFiredOrNoWordsParsedAndTruncatesPastThree()
    {
        Assert.Null(ShortPageLines.NeverFiredAllomorphsLine(new NeverFiredAllomorphsSummary(2, 0, 5, [])));
        Assert.Null(ShortPageLines.NeverFiredAllomorphsLine(new NeverFiredAllomorphsSummary(2, 2, 0,
            [new NeverFiredAllomorph(CanonicalId.Mint().Value, "ga", "ka", ["/ w _ po #"])])));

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
