using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>What a Trial says, as it is queued, about gold words the Baseline reads no way.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class TrialOpenWordsNoticeTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.UniqueScratch("motif-open-notice-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(false, "2 approved or gold words have no reading")]
    [InlineData(true, "1 approved or gold word has no reading")]
    public void GoldWordsWithoutAReadingAreCountedUnlessDeclaredOpen(bool declareOne, string expected)
    {
        string path, vernacular;
        using (var cache = pristine.NewScratch())
        {
            path = cache.ProjectId.Path;
            vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        }
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        string Line(string id, string word) => "{\"caseId\":\"" + id + "\",\"word\":\"" + word +
            "\",\"writingSystemId\":\"" + vernacular +
            "\",\"source\":{\"citation\":\"list\"},\"expectationRefs\":[]}\n";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "gold.jsonl"),
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" + Line("a", "alpha") + Line("b", "beta"));
        File.WriteAllText(ProjectConfigurationReader.PathFor(project),
            "[gate]\nword-sets = [\"good\"]\n" +
            "[[review-word-set]]\nid = \"good\"\nname = \"Good\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var draft = ProposalCommands.New(new(path, Version, "open", "Nothing"), TestActors.Person);
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "parser"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        var said = new List<string>();

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId, Words: ["sag"])
        {
            ExpectedOpen = declareOne ? ["beta\tlater"] : null,
        }, _root, parser, CancellationToken.None, onProgress: said.Add);

        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        Assert.Contains(expected, trial.Value!.OpenWordsNotice, StringComparison.Ordinal);
        Assert.Contains("--select open", trial.Value.OpenWordsNotice, StringComparison.Ordinal);
        Assert.Contains(trial.Value.OpenWordsNotice, said);
    }
}
