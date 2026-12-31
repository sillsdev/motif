using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>A Trial of a small change finds its set by a screen when an earlier assess timed the words.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ScreenCostTrialTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASmallChangeOnALongListIsScreenedAfterAnAssessSlowerThanTypical(bool grammarChangedSince)
    {
        var more = Enumerable.Range(0, 500).Select(n => $"more{(char)('a' + n / 26)}{(char)('a' + n % 26)}").ToArray();
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, more);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "cost-root");
        Directory.CreateDirectory(root);
        var parser = FakeParser.Copy(Path.Combine(root, "parser"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            Words = more.Select(word => new { Word = word, Outcome = "complete", ElapsedMs = 400, ParserWork = 1000 }).ToArray(),
            ScreenAnswers = more.ToDictionary(word => word, _ => "no"),
            ScreenAffected = more.ToDictionary(word => word, _ => "no"),
        });
        using var pin = AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = parser });
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var assessed = AssessCommand.Assess(new AssessRequest(path, new SelectionRequest(false, [], more, false, null),
            NoBackground: true), root, parser, null, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        if (grammarChangedSince)
        {
            using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadCache(path))
            {
                var form = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .First(entry => entry.Guid != pristine.Seed.FirstEntryId).LexemeFormOA;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                    () => form.Form.VernacularDefaultWritingSystem = TsStringUtils.MakeString("later", cache.DefaultVernWs));
                new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
            }
            FakeParser.WriteGrammarDigest(parser, new string('c', 64));
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        }
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, version, "cost", "cost"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(path, version, "cost",
            CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "cost", "cost", "Why cost is right.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, "cost"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(path, version, finalized.Value!.ProposalId), null,
            null, CancellationToken.None);

        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
        var affected = frozen.Value!.Affected!;
        output.WriteLine($"{affected.Count} of {affected.UniverseWords} in the set, {frozen.Value.Words!.Count} parsed; " +
            $"{affected.ScreenCost?.Line}");
        Assert.Equal(TrialScreenCost.Screened, affected.ScreenCost?.Decision);
        // After the change the saved parses are of another Baseline, so only the estimate and the screen carry over.
        if (grammarChangedSince) return;
        Assert.True(affected.Count < 10, $"{affected.Count} of {affected.UniverseWords} in the set");
        // The set and the canary, not the whole list.
        Assert.True(frozen.Value.Words.Count < affected.UniverseWords / 2,
            $"{frozen.Value.Words.Count} of {affected.UniverseWords} parsed");
    }
}
