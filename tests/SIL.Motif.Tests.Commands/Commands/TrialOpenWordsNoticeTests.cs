using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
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

    [Fact]
    public void UnfinishedWordsAreNotCountedAsOpenAndUnfinishedOrAbsentLowercaseTwinsDoNotHideCapitalizedWords()
    {
        var path = pristine.CopyProjectFile();
        var assessmentId = "assessment/" + Guid.NewGuid().ToString("N");
        var analysis = new ParseAnalysis([new ParseMorph(
            pristine.Seed.FirstLexemeFormId.ToString("D"),
            Guid.NewGuid().ToString("D"), null, null)]);
        AssessedWord Word(string form, string outcome, bool hasReading = false) =>
            new(form, outcome, [])
            {
                Morphology = new ParseWordEvidence("pangloss.parse-analysis", 0, form, 0, false, false, false,
                    hasReading ? [analysis] : [], []),
            };
        using (var database = ProjectMotifDatabase.Open(path))
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                assessmentId, null, null, "pangloss", "Coverage", "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("scope", ["open", "memcap", "skipped", "CapOpen", "capopen", "CapRead", "capread", "CapAbsent"]), "none", "1"),
                "{}", null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words(
                [
                    Word("open", "no-analysis"),
                    Word("memcap", "memory-capped"),
                    Word("skipped", "skipped"),
                    Word("CapOpen", "no-analysis"),
                    Word("capopen", "memory-capped"),
                    Word("CapRead", "no-analysis"),
                    Word("capread", "analysed", hasReading: true),
                    Word("CapAbsent", "no-analysis"),
                ], null)));
        }
        var cases = new[] { "open", "memcap", "skipped", "CapOpen", "CapRead", "CapAbsent" }
            .Select(word => new ReviewPlannedCase(word, word, word, "ws", null,
                [new ReviewMembership("good", word, "regression", 1, null, null, [])], []))
            .ToArray();
        var snapshot = new FrozenReviewInputs("ws-key", "prop", "scope", "manifest", null, [], [], cases);
        var request = new EnqueueTrialRequest(path, Version, "prop")
        {
            ReviewSnapshot = snapshot,
            ReviewBeforeExpansions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CapOpen"] = "capopen",
                ["CapRead"] = "capread",
                ["CapAbsent"] = "capabsent",
            },
        };

        var notice = TrialOpenWords.Notice(request, [(cases.Select(item => item.CaseKey).ToArray(), [assessmentId])]);

        Assert.NotNull(notice);
        Assert.Contains("3 approved or gold words have no reading", notice, StringComparison.Ordinal);
    }
}
