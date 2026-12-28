using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Config;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Projection.Review;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>check</c> and a Trial over the same readings of the same words reach the same verdict.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class CheckTrialParityTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var folder in _folders)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Approved is the approved reading, respelled the same entries by another allomorph, plain and other the rest.
    [Theory]
    [InlineData("replaced", "approved", "approved", "plain", "plain2", TrialGateState.Green)]
    [InlineData("approved replaced", "approved", "respelled", "plain", "plain", TrialGateState.Loss)]
    [InlineData("stopped", "approved", "approved", "plain", "", TrialGateState.Loss)]
    [InlineData("approved lost", "approved", "other", "plain", "plain", TrialGateState.Loss)]
    [InlineData("doubled", "approved", "approved other", "plain", "plain", TrialGateState.Unmeasured)]
    [InlineData("third reading", "approved other", "approved other plain", "plain", "plain", TrialGateState.Unmeasured)]
    [InlineData("unapproved swapped", "approved", "approved", "plain", "other", TrialGateState.Green)]
    [InlineData("split", "approved", "approved", "plain", "plain2 other", TrialGateState.Unmeasured)]
    public void CheckAndATrialAgree(string which, string approvedBefore, string approvedAfter, string otherBefore,
        string otherAfter, TrialGateState expected)
    {
        var (project, readings) = Project();
        string[] words = [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm];
        var before = new[] { approvedBefore, otherBefore };
        var after = new[] { approvedAfter, otherAfter };

        var check = Check(project, words, readings, before, after);

        Assert.Equal(expected, check.Verdict);
        Assert.Equal(expected, TrialOf(project, words, readings, before, after).State);
        if (which is "replaced" or "split")
        {
            var pair = Assert.Single(check.SameReading.Rows);
            Assert.Equal(SeededProject.UnanalysedWordForm, pair.Word);
            Assert.NotEqual(pair.Before, pair.After);
            Assert.Equal(0, check.Lost.Total);
            Assert.Equal(which == "split" ? 1 : 0, check.Gained.Total);
            if (which == "split") Assert.Equal((1, 2), (check.Gained.Rows[0].Before, check.Gained.Rows[0].After));
        }
        if (which == "approved replaced")
        {
            Assert.Equal(SeededProject.AnalysedWordForm, Assert.Single(check.LostApproved.Rows).Word);
            Assert.Single(check.SameReading.Rows);
        }
        if (which == "stopped")
        {
            Assert.Equal(SeededProject.UnanalysedWordForm, Assert.Single(check.StoppedParsing.Rows).Word);
            Assert.Equal(0, check.Lost.Total);
        }
        if (which is "doubled" or "third reading" or "split")
        {
            Assert.NotNull(check.Hold);
            var row = Assert.Single(check.Doubled.Rows);
            var had = which == "third reading" ? 2 : 1;
            Assert.Equal((had, had + 1), (row.Before, row.After));
        }
    }

    [Theory]
    [InlineData(150, TrialGateState.Green)]
    [InlineData(151, TrialGateState.Unmeasured)]
    public void CheckAndATrialAgreeOnParserWork(long after, TrialGateState expected)
    {
        var (project, readings) = Project();
        string[] words = [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm];
        string[] side = ["approved", "plain"];
        (long Before, long After) work = (100, after);

        var check = Check(project, words, readings, side, side, work);
        var trial = TrialOf(project, words, readings, side, side, work);

        Assert.Equal(expected, check.Verdict);
        Assert.Equal(expected, trial.State);
        if (expected == TrialGateState.Green)
        {
            Assert.Null(check.Hold);
            return;
        }
        const string rise = "Parser work rose to 1.51x (200 -> 302 over 2 word(s)), above the limit of 1.5x.";
        Assert.Contains(rise, check.Hold, StringComparison.Ordinal);
        Assert.Contains("--expect-work", check.Hold, StringComparison.Ordinal);
        Assert.Contains(rise, trial.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckAndATrialLeaveAWordTheScreenRejectedOutOfParserWork()
    {
        var (project, readings) = Project();
        string[] words = [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm];

        var check = Check(project, words, readings, ["approved", ""], ["approved", "plain"], (100, 400),
            screenedBefore: SeededProject.UnanalysedWordForm);

        Assert.Equal((1, 1), (check.ParserWork.Words, check.ParserWork.LeftOut.Screened));
        Assert.Equal((100L, 400L), (check.ParserWork.Before, check.ParserWork.After));
    }

    // The one difference from the Trial: a word the Draft did not leave without a reading does not fail a check.
    [Theory]
    [InlineData("")]
    [InlineData(NotSegmentable)]
    public void AGoldWordWithNoReadingBeforeOrAfterHoldsOnlyTheTrial(string answer)
    {
        var (project, readings) = Project();
        string[] words = [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm];
        string[] side = [answer, "plain"];

        var check = Check(project, words, readings, side, side);
        var trial = TrialOf(project, words, readings, side, side);

        Assert.Equal(TrialGateState.Unmeasured, trial.State);
        Assert.Equal("Holds: 1 approved or gold word(s) with no reading (report.openWords). " +
            TrialGateEvaluation.OpenReason([SeededProject.AnalysedWordForm]), trial.Reason);
        Assert.Equal(TrialGateState.Green, check.Verdict);
        Assert.Equal([SeededProject.AnalysedWordForm], check.OpenWords.Rows);
        Assert.Null(check.Hold);
    }

    [Fact]
    public void AProjectWithoutABaselineIsStillCheckedAndNamesTheSelectionSetItCouldNotRead()
    {
        var (project, readings) = Project(baseline: false);
        var located = new ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        File.WriteAllText(ProjectConfigurationReader.PathFor(located),
            "[gate]\nword-sets = [\"picked\"]\n[[review-word-set]]\nid = \"picked\"\nname = \"p\"\nrole = \"regression\"\nselection = \"Picked\"\n");
        string[] words = [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm];
        string[] side = ["approved", "plain"];

        var check = Check(project, words, readings, side, side);

        Assert.Equal("saved-project", check.ComparedWith);
        Assert.Equal(["picked"], check.GateSetsNotRead);
        Assert.Equal(TrialGateState.Green, check.Verdict);
    }

    private (string Path, Dictionary<string, ParseMorph[]> Readings) Project(bool baseline = true)
    {
        string path;
        var readings = new Dictionary<string, ParseMorph[]>(StringComparer.Ordinal);
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
            var first = entries.GetObject(pristine.Seed.FirstEntryId);
            var second = entries.GetObject(pristine.Seed.SecondEntryId);
            IMoStemAllomorph other = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                other = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                first.AlternateFormsOS.Add(other);
                other.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("other", cache.DefaultVernWs));
            });
            ParseMorph Morph(IMoForm form, ILexEntry entry) => new(form.Guid.ToString("D"),
                entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D"), null, null);
            var end = Morph(second.LexemeFormOA, second);
            readings["approved"] = [Morph(first.LexemeFormOA, first), end];
            readings["respelled"] = [Morph(other, first), end];
            readings["plain"] = [Morph(first.LexemeFormOA, first)];
            readings["plain2"] = [Morph(other, first)];
            readings["other"] = [end];
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-check-parity-").FullName;
        _folders.Add(root);
        if (baseline) Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        Assert.True(ProposalCommands.New(new(path, Version, "parity", "Nothing"), TestActors.Person).Succeeded);
        return (path, readings);
    }

    private static ParseWordEvidence Evidence(int index, string word, string named,
        Dictionary<string, ParseMorph[]> readings) => new("pangloss.parse-analysis", index, word, 1, false, false,
        named == NotSegmentable,
        named.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(name => name != NotSegmentable)
            .Select(name => new ParseAnalysis(readings[name])).ToArray(),
        []);

    private const string NotSegmentable = "not-segmentable";

    // The parser answers the first batch with the readings before and the second with those after.
    private static CheckResponse Check(string project, string[] words, Dictionary<string, ParseMorph[]> readings,
        string[] before, string[] after, (long Before, long After)? work = null, string? screenedBefore = null)
    {
        var batches = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var batch = Assert.IsType<PanGlossRequest.Batch>(request);
                var first = batches++ == 0;
                var side = first ? before : after;
                Directory.CreateDirectory(batch.WorkDirectory!);
                var steps = first ? work?.Before : work?.After;
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "out.tsv"), steps is null ? [] : batch.Words.Select((word, index) =>
                    first && word == screenedBefore ? $"{index}\t{word}\t0\tSCREENED\t-\t0"
                        : $"{index}\t{word}\t1\tok\t-\t{steps}"));
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "analyses.jsonl"), batch.Words.Select((word, index) =>
                    JsonSerializer.Serialize(Evidence(index, word, side[Array.IndexOf(words, word)], readings) with
                        {
                            Screened = first && word == screenedBefore,
                            ElapsedMs = first && word == screenedBefore ? 0 : 1,
                        },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web))));
                return new PanGlossOutcome.Completed(string.Empty, string.Empty, TimeSpan.Zero);
            },
        };
        var outcome = CheckCommand.Run(new CheckRequest(project, "parity", words), "pangloss", CancellationToken.None,
            invoker);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private TrialGate TrialOf(string path, string[] words, Dictionary<string, ParseMorph[]> readings, string[] before,
        string[] after, (long Before, long After)? work = null)
    {
        IReadOnlyList<ReviewAssertion> approved;
        ParseWordEvidence[] oldRows, newRows;
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(path))
        {
            approved = ReviewExpectationProjection.ReadApproved(cache).Values.SelectMany(value => value).ToArray();
            var signatures = new ReadingSignatureReader(cache);
            ParseWordEvidence[] Frozen(string[] side) => words.Select((word, index) =>
            {
                var evidence = Evidence(index, word, side[index], readings);
                return evidence with { Analyses = evidence.Analyses.Select(signatures.CaptureVerified).ToArray() };
            }).ToArray();
            oldRows = Frozen(before);
            newRows = Frozen(after);
        }
        using var fixture = new SqliteProjectFixture();
        AssessedWord Row(ParseWordEvidence row) =>
            new(row.Word, row.Analyses.Count > 0 ? "analysed" : "no-analysis", []) { Morphology = row };
        var forms = words.Select((word, index) => new ProposalCompareExports.FormSpec(word, [], [])
            {
                Rows = (Row(oldRows[index]) with { ParserWork = work?.Before },
                    Row(newRows[index]) with { ParserWork = work?.After }),
            }).ToArray();
        string proposal = null!;
        Assert.True(ProjectStoreCommand.Run(fixture.Project, MotifProductVersion.CurrentText, (database, project) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, project, forms, jobId: "job/parity",
                freeze: inputs => inputs with
                {
                    Cases = inputs.Cases.Select(item => item.Word == SeededProject.AnalysedWordForm
                        ? item with { Assertions = approved } : item).ToArray(),
                });
            return CommandOutcome<string>.Success(proposal);
        }).Succeeded);
        var read = TrialReviewReads.ReadJobAfterWait(fixture.Project, MotifProductVersion.CurrentText, proposal, "job/parity",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return Assert.IsType<AvailableTrialResult>(read.Value).Gate!;
    }
}
