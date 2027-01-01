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
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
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

    [Fact]
    public void CheckAndATrialAgreeOnAnApprovedReadingCarriedThroughAMerge()
    {
        var (project, readings) = Project();
        string[] words = [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm];
        string firstMsa, secondMsa, firstForm, secondForm, firstSense, secondSense;
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(project))
        {
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
            var first = entries.GetObject(pristine.Seed.FirstEntryId);
            var second = entries.GetObject(pristine.Seed.SecondEntryId);
            static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
            (firstMsa, secondMsa) = (Id(first.MorphoSyntaxAnalysesOC.First().Guid), Id(second.MorphoSyntaxAnalysesOC.First().Guid));
            (firstForm, secondForm) = (Id(first.LexemeFormOA.Guid), Id(second.LexemeFormOA.Guid));
            (firstSense, secondSense) = (Id(first.SensesOS[0].Guid), Id(second.SensesOS[0].Guid));
        }
        var end = readings["approved"][1];
        var start = readings["approved"][0];
        // The check really merges, which keeps the moved form; the Trial's recorded merge absorbs it.
        readings["checked"] = [start with { Msa = end.Msa }, end];
        readings["checkedPlain"] = [readings["plain"][0] with { Msa = end.Msa }];
        readings["recorded"] = [end, end];
        readings["recordedPlain"] = [end];
        var composed = ProposalCommands.ComposeIntent(new(project, Version, "parity", "compose-merge-lexical-entries",
            JsonSerializer.Serialize(new
            {
                entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value,
                into = CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value,
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var step = JsonSerializer.SerializeToElement(new
        {
            entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value,
            into = CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value,
            msas = new Dictionary<string, string> { [firstMsa] = secondMsa },
            allomorphs = new Dictionary<string, string> { [firstForm] = secondForm },
            senses = new Dictionary<string, string> { [firstSense] = secondSense },
        });

        var check = Check(project, words, readings, ["approved", "plain"], ["checked", "checkedPlain"]);
        var trial = TrialOf(project, words, readings, ["approved", "plain"], ["recorded", "recordedPlain"],
            merges: [step]);

        Assert.Equal(0, check.LostApproved.Total);
        Assert.Null(check.Hold);
        Assert.Equal(TrialGateState.Green, check.Verdict);
        Assert.Equal(TrialGateState.Green, trial.State);
    }

    [Fact]
    public void CheckAndATrialAgreeOnACapitalisedGoldWordTheParserRejectsAsWritten()
    {
        var (check, trial) = Capitalised((NotSegmentable, "plain"), ("plain plain2", "plain"));

        const string held = "1 gold word(s) lost a reading";
        Assert.Contains(held, check.Hold ?? "", StringComparison.Ordinal);
        Assert.Contains(held, trial.Reason ?? "", StringComparison.Ordinal);
    }

    // The word as written gains a reading; what matters is where the reading it had still is.
    [Theory]
    [InlineData(NotSegmentable, "plain", "approved", "approved", false, TrialGateState.Green, false)]
    [InlineData("", "plain", "approved", "approved", false, TrialGateState.Green, false)]
    [InlineData(NotSegmentable, "plain", "approved", "plain", false, TrialGateState.Unmeasured, true)]
    [InlineData(NotSegmentable, "plain", "approved", Capped, false, TrialGateState.Unmeasured, false)]
    [InlineData("approved", "plain", "plain", "plain", true, TrialGateState.Loss, false)]
    public void CheckAndATrialAgreeOnACapitalisedWordThatGainsAReadingAsWritten(string writtenBefore, string writtenAfter,
        string lowerBefore, string lowerAfter, bool approvedAsWritten, TrialGateState expected, bool goldLoss)
    {
        var (check, trial) = Capitalised((writtenBefore, writtenAfter), (lowerBefore, lowerAfter), approvedAsWritten);

        Assert.Equal(expected, trial.State);
        Assert.Equal(expected, check.Verdict);
        if (goldLoss)
        {
            Assert.Contains("1 gold word(s) lost a reading", check.Hold ?? "", StringComparison.Ordinal);
            Assert.Contains("1 gold word(s) lost a reading", trial.Reason ?? "", StringComparison.Ordinal);
        }
        if (expected == TrialGateState.Green) Assert.Null(check.Hold);
        if (lowerAfter == Capped)
        {
            Assert.DoesNotContain("lost a reading", trial.Reason ?? "", StringComparison.Ordinal);
            Assert.Equal("Walked", Assert.Single(check.Unknown.Rows).Word);
        }
    }

    // The word now reads another way as written, so only the lowercase form could show the reading it had is kept.
    [Theory]
    [InlineData(Capped)]
    [InlineData(TimedOut)]
    [InlineData("unknown")]
    public void CheckAndATrialAgreeWhenTheLowercaseFormCannotSayWhatItKept(string lowerAfter)
    {
        var (check, trial) = Capitalised((NotSegmentable, "plain"), ("approved", lowerAfter));

        Assert.Equal(TrialGateState.Unmeasured, trial.State);
        Assert.Equal(TrialGateState.Unmeasured, check.Verdict);
    }

    [Fact]
    public void AReadingLostOnlyThroughTheLowercaseFormCanBeExpectedByItsAnalysisId()
    {
        string lost = null!;
        var (_, trial) = Capitalised((NotSegmentable, NotSegmentable), ("approved plain", "plain"),
            declare: before => ["Walked\t" + (lost = before.Analyses[0].Signature!.Id)]);

        var declarations = Assert.IsType<TrialLossDeclarations>(Report!.LossDeclarations);
        Assert.Equal([], declarations.AfterTrialRefused);
        Assert.Equal(["Walked"], declarations.AfterTrialExcused);
        Assert.Equal(lost, Assert.Single(Report.Losses!.NewlyLostReadings, row => row.Signature is not null).ReadingIdentity);
    }

    private ReportView? Report { get; set; }

    private (CheckResponse Check, TrialGate Trial) Capitalised((string Before, string After) written,
        (string Before, string After) lowercase, bool approvedAsWritten = false,
        Func<ParseWordEvidence, string[]>? declare = null)
    {
        var (project, readings) = Project(capitalApproved: approvedAsWritten ? "Walked" : null);
        const string word = "Walked";
        const string lower = "walked";
        string writingSystem;
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(project))
            writingSystem = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var located = new ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        File.WriteAllText(ProjectConfigurationReader.PathFor(located),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(project)!, "gold.jsonl"),
        [
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
            "{\"caseId\":\"one\",\"word\":\"" + word + "\",\"writingSystemId\":\"" + writingSystem +
                "\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}",
        ]);
        string Named(string form, bool first) => form == word
            ? first ? written.Before : written.After
            : first ? lowercase.Before : lowercase.After;
        var batches = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                if (request is PanGlossRequest.GrammarHealth) return NothingDropped();
                var batch = Assert.IsType<PanGlossRequest.Batch>(request);
                var first = batches++ == 0;
                Directory.CreateDirectory(batch.WorkDirectory!);
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "out.tsv"), []);
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "analyses.jsonl"), batch.Words.Select((form, index) =>
                    JsonSerializer.Serialize(Evidence(index, form, Named(form, first), readings),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web))));
                return new PanGlossOutcome.Completed(string.Empty, string.Empty, TimeSpan.Zero);
            },
        };
        var outcome = CheckCommand.Run(new CheckRequest(project, "parity", [word]), "pangloss", CancellationToken.None,
            invoker);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);

        ParseWordEvidence oldWritten, newWritten, oldLower, newLower;
        IReadOnlyList<ReviewAssertion> approved;
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(project))
        {
            approved = !approvedAsWritten ? [] : ReviewExpectationProjection.ReadApproved(cache).Values
                .SelectMany(value => value).ToArray();
            var signatures = new ReadingSignatureReader(cache);
            ParseWordEvidence Signed(string form, bool first)
            {
                var evidence = Evidence(0, form, Named(form, first), readings);
                return evidence with { Analyses = evidence.Analyses.Select(signatures.CaptureVerified).ToArray() };
            }
            (oldWritten, newWritten) = (Signed(word, true), Signed(word, false));
            (oldLower, newLower) = (Signed(lower, true), Signed(lower, false));
        }
        using var fixture = new SqliteProjectFixture();
        AssessedWord Row(ParseWordEvidence row) => new(row.Word,
            row.Capped ? "capped" : row.TimedOut ? "timed-out" : row.InvalidShape ? "skipped" : row.Analyses.Count > 0 ? "analysed" : "no-analysis", []) { Morphology = row };
        string proposal = null!;
        Assert.True(ProjectStoreCommand.Run(fixture.Project, MotifProductVersion.CurrentText, (database, at) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, at,
                [new ProposalCompareExports.FormSpec(word, [], [])
                {
                    Rows = (Row(oldWritten), Row(newWritten)), LowercaseRows = ([oldLower], [newLower]),
                }],
                jobId: "job/capital", expectedLosses: declare?.Invoke(oldLower), freeze: inputs => inputs with
                {
                    Cases = [.. inputs.Cases.Select(item => item with
                    {
                        Assertions = approved, Memberships = [new ReviewMembership("gold", "one", "regression", 1, null, null, [])],
                    })],
                });
            return CommandOutcome<string>.Success(proposal);
        }).Succeeded);
        var read = TrialReviewReads.ReadJobAfterWait(fixture.Project, MotifProductVersion.CurrentText, proposal, "job/capital",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var available = Assert.IsType<AvailableTrialResult>(read.Value);
        Report = available.Report;
        var trial = available.Gate!;

        return (outcome.Value!, trial);
    }

    [Fact]
    public void ACheckWithMoreCausesThanAReportNamesGivesEveryDeclarationLine()
    {
        const int count = 12;
        var words = Enumerable.Range(10, count).Select(number => "w" + number).ToArray();
        static CheckCommand.Answer Answer(string word, params int[] numbers)
        {
            var analyses = numbers.Select(number => new ParseAnalysis(
                [new ParseMorph(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, null)])
            {
                Signature = Review.TrialReadingDeltaTests.Sig(number),
                MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
            }).ToArray();
            return new CheckCommand.Answer([.. numbers.Select(number =>
                new CheckCommand.Reading("r" + number, "r" + number, "s" + number, analyses[0]))], null, null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, word, 1, false, false, false, analyses, []),
            };
        }
        var cases = words.Select((word, index) => new ReviewPlannedCase("case/" + index, "key/" + word, word, "qaa", null,
            [new ReviewMembership("gold", word, "regression", 1, null, null, [])], [])).ToArray();

        var check = CheckCommand.Compare(words, [], LowercasePass.ForTag("qaa"),
            words.Select((word, index) => (word, Answer: Answer(word, index + 1, 500))).ToDictionary(item => item.word, item => item.Answer),
            words.ToDictionary(word => word, word => Answer(word, 500)), cases);

        Assert.Equal(count, check.Hold!.Split("declare with the line").Length - 1);
    }

    [Fact]
    public void CheckNamesTheStopOfTheLowercaseFormOfAWordRejectedAsWritten()
    {
        CheckCommand.Answer rejected = new([], "not-segmentable", null);
        var before = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = rejected, ["walked"] = new([new CheckCommand.Reading("r", "r")], null, null),
        };
        var after = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = rejected, ["walked"] = new([], "capped", null),
        };

        var check = CheckCommand.Compare(["Walked"], [], LowercasePass.ForTag("qaa"), before, after);

        Assert.Equal("capped", Assert.Single(check.Unknown.Rows).Why);
    }

    [Fact]
    public void ALowercaseFormThatStopsParsingIsALossForAWordRejectedAsWritten()
    {
        CheckCommand.Answer rejected = new([], "not-segmentable", null);
        var before = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = rejected, ["walked"] = new([new CheckCommand.Reading("r", "walk-ed", "s", null)], null, null),
        };
        var after = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = rejected, ["walked"] = new([], null, null),
        };

        var check = CheckCommand.Compare(["Walked"], [], LowercasePass.ForTag("qaa"), before, after);

        var stopped = Assert.Single(check.StoppedParsing.Rows);
        Assert.Equal("Walked", stopped.Word);
        Assert.Equal(["walk-ed"], stopped.Readings);
        Assert.Equal(0, check.Unknown.Total);
        Assert.Equal(TrialGateState.Loss, check.Verdict);
    }

    [Fact]
    public void BothSpellingsNamedCountOneLostWord()
    {
        CheckCommand.Answer rejected = new([], "not-segmentable", null);
        var before = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = rejected, ["walked"] = new([new CheckCommand.Reading("r", "walk-ed", "s", null)], null, null),
        };
        var after = new Dictionary<string, CheckCommand.Answer> { ["Walked"] = rejected, ["walked"] = new([], null, null) };

        var check = CheckCommand.Compare(["Walked", "walked"], [], LowercasePass.ForTag("qaa"), before, after);

        Assert.Equal("walked", Assert.Single(check.StoppedParsing.Rows).Word);
        Assert.Equal(0, check.Lost.Total);
    }

    [Fact]
    public void CheckAndATrialAgreeOnAffixAllomorphSwapAndOneToTwoCountIncrease()
    {
        var (project, readings) = Project(seed: (cache, map) =>
        {
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
            var first = entries.GetObject(pristine.Seed.FirstEntryId);
            var affixEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var affixA = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            affixEntry.LexemeFormOA = affixA;
            affixA.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("-a", cache.DefaultVernWs));
            var affixB = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            affixEntry.AlternateFormsOS.Add(affixB);
            affixB.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("-b", cache.DefaultVernWs));
            var affixMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            affixEntry.MorphoSyntaxAnalysesOC.Add(affixMsa);
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            affixEntry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = affixMsa;
            sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("SFX", cache.DefaultAnalWs));
            var stem = new ParseMorph(first.LexemeFormOA.Guid.ToString("D"),
                first.MorphoSyntaxAnalysesOC.First().Guid.ToString("D"), null, null);
            map["affixA"] = [stem, new ParseMorph(affixA.Guid.ToString("D"), affixMsa.Guid.ToString("D"), null, null)];
            map["affixB"] = [stem, new ParseMorph(affixB.Guid.ToString("D"), affixMsa.Guid.ToString("D"), null, null)];
        });

        string[] words = [SeededProject.UnanalysedWordForm];
        // Case 2: 1-to-1 affix allomorph replacement -> Green in both check and Trial, surfaced in AllomorphChanges.
        var swapCheck = Check(project, words, readings, ["affixA"], ["affixB"]);
        var swapTrial = TrialOf(project, words, readings, ["affixA"], ["affixB"]);
        Assert.Equal(TrialGateState.Green, swapCheck.Verdict);
        Assert.Equal(TrialGateState.Green, swapTrial.State);
        Assert.Equal(0, swapCheck.Lost.Total);
        Assert.Equal(0, swapCheck.Gained.Total);
        Assert.Equal(1, swapCheck.AllomorphChanges!.Total);

        // 1 -> 2 count increase (A -> A + B) stays Unmeasured/Doubled in both check and Trial.
        var twoCheck = Check(project, words, readings, ["affixA"], ["affixA affixB"]);
        var twoTrial = TrialOf(project, words, readings, ["affixA"], ["affixA affixB"]);
        Assert.Equal(TrialGateState.Unmeasured, twoCheck.Verdict);
        Assert.Equal(TrialGateState.Unmeasured, twoTrial.State);
        Assert.Single(twoCheck.Doubled.Rows);
    }

    [Fact]
    public void CheckAndATrialAgreeOnNarrowedUnresolvedStemSenses()
    {
        string stemEntryId = "", stemMsaId = "", stemAlloId = "", s1 = "", s2 = "", s3 = "";
        var (project, _) = Project(seed: (cache, _) =>
        {
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
            var first = entries.GetObject(pristine.Seed.FirstEntryId);
            var msa = first.MorphoSyntaxAnalysesOC.First();
            while (first.SensesOS.Count < 3)
            {
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                first.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("g" + first.SensesOS.Count, cache.DefaultAnalWs));
            }
            stemEntryId = CanonicalId.FromGuid(first.Guid).Value;
            stemMsaId = CanonicalId.FromGuid(msa.Guid).Value;
            stemAlloId = CanonicalId.FromGuid(first.LexemeFormOA.Guid).Value;
            s1 = CanonicalId.FromGuid(first.SensesOS[0].Guid).Value;
            s2 = CanonicalId.FromGuid(first.SensesOS[1].Guid).Value;
            s3 = CanonicalId.FromGuid(first.SensesOS[2].Guid).Value;
        });

        CheckCommand.Answer SignedAnswer(string word, params string[] cands)
        {
            var sig = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
                new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(
                    stemEntryId, null, [.. cands],
                    SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Ambiguous,
                    stemMsaId, stemAlloId, null, IsStem: true, Derivation: null, []),
            ]);
            var morph = new ParseMorph(CanonicalId.Parse(stemAlloId).ToGuid().ToString("D"),
                CanonicalId.Parse(stemMsaId).ToGuid().ToString("D"), null, null);
            var analysis = new ParseAnalysis([morph])
            {
                Signature = sig,
                MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
            };
            return new CheckCommand.Answer([new CheckCommand.Reading("k", "t", "s", analysis)], null, null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, word, 1, false, false, false, [analysis], []),
            };
        }

        // Non-gold word: narrowed stem sense candidates are Green and listed in senseReduced.
        var word = SeededProject.UnanalysedWordForm;
        var check = CheckCommand.Compare([word], [], LowercasePass.ForTag("qaa"),
            new Dictionary<string, CheckCommand.Answer> { [word] = SignedAnswer(word, s1, s2, s3) },
            new Dictionary<string, CheckCommand.Answer> { [word] = SignedAnswer(word, s1, s2) },
            []);
        Assert.Equal(TrialGateState.Green, check.Verdict);
        Assert.Null(check.Hold);
        Assert.Equal(0, check.Lost.Total);
        Assert.Equal(1, check.SenseReduced!.Total);

        // Matching Trial check via WordComparisonEngine.
        using var fixture = new SqliteProjectFixture();
        AssessedWord Row(CheckCommand.Answer a) => new(word, "analysed", []) { Morphology = a.Evidence };
        string proposal = null!;
        Assert.True(ProjectStoreCommand.Run(fixture.Project, MotifProductVersion.CurrentText, (database, at) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, at,
                [new ProposalCompareExports.FormSpec(word, [], [])
                {
                    Rows = (Row(SignedAnswer(word, s1, s2, s3)), Row(SignedAnswer(word, s1, s2))),
                }],
                jobId: "job/sense-narrow");
            return CommandOutcome<string>.Success(proposal);
        }).Succeeded);
        var read = TrialReviewReads.ReadJobAfterWait(fixture.Project, MotifProductVersion.CurrentText, proposal, "job/sense-narrow",
            TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var available = Assert.IsType<AvailableTrialResult>(read.Value);
        Assert.Equal(TrialGateState.Green, available.Gate!.State);
        Assert.Equal(0, available.Report.Losses!.PartialLosses!.WordCount);
        Assert.Equal(1, available.Report.Losses.PartialLosses.SenseReduced!.WordCount);
    }

    [Fact]
    public void CheckCompareFailsClosedWhenEvidenceAnalysesArePartiallyUnsigned()
    {
        static string Cid(int n, short k) => CanonicalId.FromGuid(new Guid(n, k, 0, new byte[8])).Value;
        var beforeSig = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
            new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(Cid(1, 1), Cid(1, 4), [],
                SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Resolved, Cid(1, 2), Cid(1, 3), null, true, null, []),
            new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(Cid(10, 1), null, [],
                SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Unresolved, Cid(10, 2), Cid(100, 3), null, false, null, []),
        ]);
        var afterSig = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
            beforeSig.Morphemes[0],
            beforeSig.Morphemes[1] with { AllomorphId = Cid(101, 3) },
        ]);
        var signedBefore = new ParseAnalysis([]) { Signature = beforeSig };
        var signedAfter = new ParseAnalysis([]) { Signature = afterSig };
        var unsignedAfter = new ParseAnalysis([]) { Signature = null };
        var before = new Dictionary<string, CheckCommand.Answer>
        {
            ["w"] = new([new CheckCommand.Reading("k", "t", "s", signedBefore)], null, null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, "w", 1, false, false, false, [signedBefore], []),
            },
        };
        var after = new Dictionary<string, CheckCommand.Answer>
        {
            ["w"] = new([new CheckCommand.Reading("k", "t", "s", signedAfter)], null, null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, "w", 1, false, false, false, [signedAfter, unsignedAfter], []),
            },
        };

        var check = CheckCommand.Compare(["w"], [], LowercasePass.ForTag("qaa"), before, after, []);
        Assert.Null(check.AllomorphChanges);
        Assert.Null(check.SenseReduced);
    }

    [Fact]
    public void CheckCompareSkipsUnmeasuredWordsBeforePartialTally()
    {
        static string Cid(int n, short k) => CanonicalId.FromGuid(new Guid(n, k, 0, new byte[8])).Value;
        var beforeSig = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
            new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(Cid(1, 1), Cid(1, 4), [],
                SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Resolved, Cid(1, 2), Cid(1, 3), null, true, null, []),
            new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(Cid(10, 1), null, [],
                SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Unresolved, Cid(10, 2), Cid(100, 3), null, false, null, []),
        ]);
        var afterSig = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
            beforeSig.Morphemes[0],
            beforeSig.Morphemes[1] with { AllomorphId = Cid(101, 3) },
        ]);
        var morphBefore = new ParseMorph(new Guid(100, 3, 0, new byte[8]).ToString("D"),
            new Guid(10, 2, 0, new byte[8]).ToString("D"), null, null);
        var morphAfter = new ParseMorph(new Guid(101, 3, 0, new byte[8]).ToString("D"),
            new Guid(10, 2, 0, new byte[8]).ToString("D"), null, null);
        var aBefore = new ParseAnalysis([morphBefore]) { Signature = beforeSig, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        var aAfter = new ParseAnalysis([morphAfter]) { Signature = afterSig, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        var before = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = new([], "not-segmentable", null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, "Walked", 1, false, false, true, [], []),
            },
            ["walked"] = new([new CheckCommand.Reading("k1", "t", "s", aBefore)], null, null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, "walked", 1, false, false, false, [aBefore], []),
            },
        };
        var after = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = new([new CheckCommand.Reading("k2", "t", "s", aAfter)], null, null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, "Walked", 1, false, false, false, [aAfter], []),
            },
            ["walked"] = new([], "capped", null)
            {
                Evidence = new ParseWordEvidence("pangloss.parse-analysis", 0, "walked", 1, true, false, false, [], []),
            },
        };
        var cases = new[]
        {
            new ReviewPlannedCase("c/1", "k/1", "Walked", "qaa", null,
                [new ReviewMembership("gold", "Walked", "regression", 1, null, null, [])], []),
        };

        var check = CheckCommand.Compare(["Walked"], [], LowercasePass.ForTag("qaa"), before, after, cases);
        Assert.Equal("capped", Assert.Single(check.Unknown.Rows).Why);
        Assert.Null(check.AllomorphChanges);
    }

    private (string Path, Dictionary<string, ParseMorph[]> Readings) Project(bool baseline = true,
        string? capitalApproved = null, Action<LcmCache, Dictionary<string, ParseMorph[]>>? seed = null)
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
            readings["unknown"] = [new ParseMorph(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, null)];
            if (capitalApproved is not null)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(capitalApproved, cache.DefaultVernWs));
                    var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    foreach (var morph in readings["approved"])
                    {
                        var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                        analysis.MorphBundlesOS.Add(bundle);
                        bundle.MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>().GetObject(Guid.Parse(morph.Form!));
                        bundle.MsaRA = cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>()
                            .GetObject(Guid.Parse(morph.Msa!));
                    }
                    cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
                });
            if (seed is not null)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => seed(cache, readings));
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
        Dictionary<string, ParseMorph[]> readings) => new("pangloss.parse-analysis", index, word, 1, named == Capped, named == TimedOut,
        named == NotSegmentable,
        named.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(name => name is not (NotSegmentable or Capped or TimedOut))
            .Select(name => new ParseAnalysis(readings[name])).ToArray(),
        []);

    private const string NotSegmentable = "not-segmentable";
    private const string Capped = "capped";
    private const string TimedOut = "timed-out";

    private static PanGlossOutcome NothingDropped() =>
        new PanGlossOutcome.Completed(CheckDroppedGrammarTests.Report([]), string.Empty, TimeSpan.Zero);

    // The parser answers the first batch with the readings before and the second with those after.
    private static CheckResponse Check(string project, string[] words, Dictionary<string, ParseMorph[]> readings,
        string[] before, string[] after, (long Before, long After)? work = null, string? screenedBefore = null)
    {
        var batches = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                if (request is PanGlossRequest.GrammarHealth) return NothingDropped();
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
        string[] after, (long Before, long After)? work = null, IReadOnlyList<JsonElement>? merges = null)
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
                entryMerges: merges,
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
        var gate = Assert.IsType<AvailableTrialResult>(read.Value).Gate!;
        // The answer writes the project and Proposal into its commands; check has none to write.
        return gate with
        {
            Reason = gate.Reason?.Replace("--project " + fixture.Project + " " + proposal,
                "--project <fwdata> <proposalId>", StringComparison.Ordinal),
        };
    }
}
