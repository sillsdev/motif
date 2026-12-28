using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed partial class CorrectnessOnlyBeforeEvidenceTests
{
    [Fact]
    public void AWordformAndTextAddedForAParsedWordKeepTheRun()
    {
        const string word = "not-yet-a-wordform";
        var parser = NewParser();
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(scratch);
        var limits = new TrialLimits(TimeSpan.FromSeconds(5), ParserWorkLimit.Default);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        var first = TrialBaselines.Assess(path, [word], RootFor(path), parser, CancellationToken.None, limits);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
        {
            var services = scratch.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs));
            var text = services.GetInstance<ITextFactory>().Create();
            text.ContentsOA = services.GetInstance<IStTextFactory>().Create();
            var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            text.ContentsOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(wordform.Form.VernacularDefaultWritingSystem.Text,
                scratch.DefaultVernWs);
        });
        new FwDataProjectLoader().SavePrivate(scratch);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);

        var again = TrialBaselines.Assess(path, [word], RootFor(path), parser, CancellationToken.None, limits);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(new ParseReuseReport(1, 0, null), again.Value!.ParseReuse);
    }
}
