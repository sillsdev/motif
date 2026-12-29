using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using WordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>
/// One list of word cases run through the two places that decide a Trial's word results: the report gate and Readiness. Each row states what each decides today, so a change of rule shows as a changed row.
/// </summary>
/// <remarks>
/// A verdict reads <c>report gate | Readiness</c>.
/// A side is the Reading numbers it parsed (<c>1</c>, <c>12</c>) or one letter: n no parse, c work limit, t time limit,
/// m memory limit, k stopped with no flag, x no morphology, r rejected by the inventory, g guessed, u unresolved,
/// - no row, f Reading 1 under other feature values. Every Trial also holds one approved word that parses the same on
/// both sides. A negative word is in a set of words that should never parse.
/// </remarks>
public sealed class TrialRuleCasesTests
{
    private sealed record Word(string Before, string After, bool Gold = false, string Form = "subject", string WritingSystem = "ws",
        bool Negative = false);

    private sealed record Declared(string[]? Losses = null, string[]? GoldDoubled = null, string[]? Capped = null, string[]? Gain = null);

    /// <param name="Differs">Why the two disagree; null when they agree.</param>
    private sealed record Case(string Name, Word[] Words, string Verdict, string? Differs = null, Declared? AtStart = null,
        Declared? Later = null);

    private const string SecondWritingSystem = "ws2";
    private static readonly Declared Loss = new(Losses: ["subject"]);
    private static readonly Declared Doubled = new(GoldDoubled: ["subject\tintended"]);
    private static readonly Declared Capped = new(Capped: ["subject"]);

    private static Word[] One(string before, string after, bool gold = false) => [new(before, after, gold)];
    private static Word[] Never(string before, string after) => [new(before, after, Negative: true)];
    private static Word[] Two(string before, string after, string secondBefore, string secondAfter, bool gold = false) =>
        [new(before, after, gold), new(secondBefore, secondAfter, gold, WritingSystem: SecondWritingSystem)];

    private static readonly Case[] Cases =
    [
        new("same", One("1", "1", true), "green | ready"),
        new("changed-unapproved", One("1", "2"), "green | ready"),
        new("partial-loss-unapproved", One("12", "1"), "green | ready"),
        new("lost-unapproved", One("1", "n"), "loss | ready", "report blocks, Readiness passes"),
        new("lost-approved", One("1", "n", true), "loss | regression"),
        new("lost-declared-at-start", One("1", "n", true), "green | regression", "D6", Loss),
        new("lost-declared-later", One("1", "n", true), "green | regression", "D3 D6", Later: Loss),
        new("gained", One("n", "1"), "green | ready"),
        new("second-reading-approved", One("1", "12", true), "unmeasured | ready", "Readiness passes"),
        new("second-reading-waived-at-start", One("1", "12", true), "green | ready", AtStart: Doubled),
        new("second-reading-waived-later", One("1", "12", true), "green | ready", Later: Doubled),
        new("capped-after-parsed-before", One("1", "c", true), "unmeasured | stopped"),
        new("capped-after-no-parse-before", One("n", "c"), "unmeasured | stopped"),
        new("capped-before-only", One("c", "1"), "green | ready"),
        new("capped-both", One("c", "c"), "green | stopped", "D4"),
        new("timed-out-after", One("1", "t"), "unmeasured | stopped"),
        new("timed-out-before", One("t", "1"), "green | ready"),
        new("timed-out-both", One("t", "t"), "green | stopped", "D4"),
        new("memory-after", One("1", "m"), "unmeasured | memory"),
        new("memory-declared-at-start", One("1", "m", true), "green | memory", "D2 D6", Capped),
        new("capped-declared-at-start", One("1", "c", true), "green | stopped", "D2 D6", Capped),
        new("capped-declared-later", One("1", "c", true), "green | stopped", "D2 D6", Later: Capped),
        new("timed-out-declared-capped", One("1", "t", true), "unmeasured | stopped", AtStart: Capped),
        new("interrupted-neither-side", One("-", "-"), "green | ready"),
        new("interrupted-neither-side-approved", One("-", "-", true), "unmeasured | ready", "Readiness passes"),
        new("stopped-no-reason", One("1", "k"), "loss | ready", "report blocks as a loss, Readiness passes"),
        new("missing-after", One("1", "-"), "unmeasured | ready", "Readiness passes"),
        new("missing-before", One("-", "1"), "green | ready"),
        new("no-morphology-after", One("1", "x"), "unmeasured | no-evidence"),
        new("rejected-both", One("r", "r"), "green | ready"),
        new("rejected-after", One("1", "r"), "loss | invalid-shape"),
        new("rejected-after-declared", One("1", "r", true), "unmeasured | invalid-shape", null, Loss),
        new("gain-declared-not-gained", One("n", "n"), "green | ready", AtStart: new(Gain: ["subject"])),
        new("guessed-both", One("g", "g"), "green | ready"),
        new("unresolved-after", One("1", "u"), "green | ready"),
        new("normalisation-twins-one-lost",
            [new("1", "1", Form: "s\u00fcbject"), new("1", "n", Form: "su\u0308bject")],
            "loss | could-not-run"),
        new("shared-spelling-same", Two("1", "1", "1", "1"), "green | ready"),
        new("shared-spelling-first-lost", Two("1", "n", "1", "1"), "loss | ready", "report blocks, Readiness passes"),
        new("shared-spelling-second-lost", Two("1", "1", "1", "n"), "loss | ready", "report blocks, Readiness passes"),
        new("shared-spelling-second-lost-approved", Two("1", "1", "1", "n", true), "loss | regression"),
        new("shared-spelling-both-lost", Two("1", "n", "1", "n"), "loss | ready", "report blocks, Readiness passes"),
        new("shared-spelling-second-changed", Two("1", "1", "1", "2"), "green | ready"),
        new("shared-spelling-second-capped", Two("1", "1", "1", "c"), "unmeasured | stopped"),
        new("shared-spelling-second-absent-approved", Two("1", "1", "-", "-", true),
            "unmeasured | ready", "Readiness passes"),
        new("second-writing-system-capitalised-absent-approved",
            [new("1", "1", true, "cat"), new("-", "-", true, "Cat", SecondWritingSystem)],
            "unmeasured | ready", "Readiness passes"),
        new("shared-spelling-second-unresolved", Two("1", "1", "1", "u"), "green | ready"),
        new("guessed-both-approved", One("g", "g", true), "unmeasured | ready", "report blocks, Readiness passes"),
        new("unresolved-after-approved", One("1", "u", true), "green | ready"),
        new("negative-replaced", Never("3", "4"), "green | ready"),
        new("negative-second-reading", Never("3", "34"), "unmeasured | ready", "Readiness passes"),
        new("negative-one-of-two-replaced", Never("34", "35"), "green | ready"),
        new("gold-features-changed", One("1", "f", true), "green | ready"),
        new("gold-features-changed-beside-kept", One("12", "f2", true), "green | ready"),
    ];

    public static TheoryData<string> Names => [.. Cases.Select(item => item.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task EachDeciderGivesTheRecordedVerdict(string name)
    {
        var item = Cases.Single(candidate => candidate.Name == name);
        using var trial = await RecordedTrial.Run(item);

        var report = trial.ReportGate();
        var ready = trial.Ready();

        Assert.Equal(item.Verdict, $"{report} | {ready}");
        var agree = (report == "green") == (ready == "ready");
        Assert.Equal(agree, item.Differs is null);
    }

    [Theory]
    [InlineData("negative-replaced")]
    [InlineData("negative-second-reading")]
    [InlineData("negative-one-of-two-replaced")]
    [InlineData("gold-features-changed")]
    [InlineData("gold-features-changed-beside-kept")]
    public async Task TheReportListsTheWordAmongItsChangedReadings(string name)
    {
        using var trial = await RecordedTrial.Run(Cases.Single(candidate => candidate.Name == name));

        Assert.Equal(["subject"], trial.ChangedWords());
    }

    [Theory]
    [InlineData("negative-replaced")]
    [InlineData("negative-one-of-two-replaced")]
    [InlineData("gold-features-changed")]
    [InlineData("gold-features-changed-beside-kept")]
    public async Task TheAnswerNamesTheWordAsChanged(string name)
    {
        using var trial = await RecordedTrial.Run(Cases.Single(candidate => candidate.Name == name));

        Assert.Equal(["subject"], trial.ChangedInAnswer());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AShortAnswerNamesANeverFormOrAGoldWordBeforeAnyOther(bool negative)
    {
        Word[] words = [new("3", "4", Form: "alpha"), new("1", "2", Gold: !negative, Negative: negative)];
        using var trial = await RecordedTrial.Run(new Case("order", words, ""));

        Assert.Equal(["subject"], trial.ChangedInAnswer(limit: 1));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("14")]
    public async Task AGoldLossThatAnotherWritingSystemsGainHidesStillHolds(string after)
    {
        using var trial = await RecordedTrial.Run(new Case("hidden-loss", Two("12", after, "n", "3", gold: true), ""));

        Assert.NotEqual("green", trial.ReportGate());
    }

    private sealed class RecordedTrial : IDisposable
    {
        private readonly SqliteProjectFixture _fixture = new();
        private readonly List<ProposalCompareExports.FormSpec> _forms = [];
        private string _proposal = "";

        internal static async Task<RecordedTrial> Run(Case item)
        {
            var trial = new RecordedTrial();
            using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
                { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
            Word[] words = [new("9", "9", true, "steady"), .. item.Words];
            if (words.Any(word => word.WritingSystem == SecondWritingSystem))
                words = [words[0], new("9", "9", true, "steady", SecondWritingSystem), .. item.Words];
            trial.WriteGate(words);
            trial._forms.AddRange(words.Select(word => new ProposalCompareExports.FormSpec(word.Form, [], [], word.WritingSystem)
                { Rows = (Row(word, word.Before), Row(word, word.After)) }));
            await trial.Change(async (database, project) =>
            {
                var start = item.AtStart;
                trial._proposal = ProposalCompareExports.AddTrial(database, project, trial._forms,
                    expectedLosses: start?.Losses, expectedGoldDoubled: start?.GoldDoubled, expectedCapped: start?.Capped,
                    expectedGain: start?.Gain, freeze: inputs => Declare(project, inputs, words));
                ProposalCompareExports.RecordCurrentBaseline(database, project);
                if (item.Later is not { } later) return;
                var refreshed = await new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(
                    ProjectWorkspaceKey.Compute(project), trial._proposal, Job(database, project, trial._proposal), null,
                    later.Losses, null, later.GoldDoubled, later.Capped, "cli:test"));
                Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
            });
            return trial;
        }

        internal string ReportGate()
        {
            var state = "";
            Change((database, project) =>
            {
                var reports = new ReviewReportRepository(database);
                var latest = reports.ReadLatestForTrial(Job(database, project, _proposal))!;
                state = reports.ReadManifest(new ReviewReportId(latest.Value.ReportId))!.Summary.Gate!.State.Name();
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            return state;
        }

        internal string[] ChangedWords()
        {
            string[] words = [];
            Change((database, project) =>
            {
                var reports = new ReviewReportRepository(database);
                var latest = reports.ReadLatestForTrial(Job(database, project, _proposal))!;
                var page = new ReviewReportPages(database).ReadPage(new ReviewPageRequest(ProjectWorkspaceKey.Compute(project),
                    new ReviewReportId(latest.Value.ReportId), "wordforms", Filter: "changed"));
                words = [.. page.Items.Cast<WordRow>().Select(row => row.Word)];
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            return words;
        }

        internal string[] ChangedInAnswer(int? limit = null)
        {
            var job = "";
            Change((database, project) =>
            {
                job = Job(database, project, _proposal);
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            var answer = ProposalTrialReads.Run(new ProposalTrialRequest(_fixture.Project, _proposal, JobId: job, Limit: limit),
                TestActors.Person, FakeParser.ExecutablePath);
            Assert.True(answer.Succeeded, answer.Refusal?.Message);
            using var json = JsonDocument.Parse(answer.Value!.Json);
            return [.. json.RootElement.GetProperty("top").GetProperty("changed").GetProperty("words").EnumerateArray()
                .Select(word => word.GetString()!)];
        }

        // Apply's own choice over this Trial's Assessments, one for each writing system.
        internal string Ready()
        {
            var sides = _forms.GroupBy(form => form.WritingSystemId ?? "")
                .ToDictionary(side => side.Key, side => side.ToArray(), StringComparer.Ordinal);
            var candidates = new ProposalCommands.CandidateTrial(
                [.. sides.Keys.Order(StringComparer.Ordinal).Select(side => new ProposalCommands.CandidateRecord(side, side))],
                SeveralWritingSystems: sides.Count > 1);
            var decision = ProposalCommands.ChooseCandidate([candidates],
                side => Record(side, sides[side].Select(form => form.Rows!.Value.After)),
                (candidate, demanded) => Readiness.Evaluate(
                    Assessment("after", sides[candidate!.AssessmentId].Select(form => form.Rows!.Value.After)),
                    Assessment("before", sides[candidate.AssessmentId].Select(form => form.Rows!.Value.Before)),
                    "token", "token", gateOnRegression: true, demanded), []).Decision;
            if (decision.Reasons.Count == 0) return "ready";
            if (decision.IsRegression) return "regression";
            var reasons = string.Join(" ", decision.Reasons);
            return reasons.Contains("could not run") ? "could-not-run"
                : reasons.Contains("memory limit") ? "memory"
                : reasons.Contains("work or time limit") ? "stopped"
                : reasons.Contains("no approved-morphology evidence") ? "no-evidence"
                : reasons.Contains("not a single parseable word") ? "invalid-shape"
                : reasons;
        }

        public void Dispose() => _fixture.Dispose();

        private async Task Change(Func<MotifDatabase, ProjectLocator, Task> act)
        {
            var project = new ProjectLocator(_fixture.Project, Path.GetFileNameWithoutExtension(_fixture.Project));
            using var database = ProjectMotifDatabase.Open(_fixture.Project);
            await act(database, project);
        }

        private static string Job(MotifDatabase database, ProjectLocator project, string proposal) =>
            Trials.SelectGateJob(database, ProjectWorkspaceKey.Compute(project), proposal)!.JobId;

        private void WriteGate(Word[] words)
        {
            File.WriteAllText(Path.ChangeExtension(_fixture.Project, ".motif.toml"), "[gate]\nword-sets = [\"gold\"]\n" +
                "[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n" +
                (words.Any(word => word.Negative)
                    ? "[[review-word-set]]\nid = \"never\"\nname = \"Never\"\nrole = \"negative\"\nmanifest = \"never.jsonl\"\n" : ""));
            WriteSet(GoldPath(_fixture.Project), words.Where(word => word.Gold));
            if (words.Any(word => word.Negative)) WriteSet(NeverPath(_fixture.Project), words.Where(word => word.Negative));
        }

        private static void WriteSet(string path, IEnumerable<Word> words)
        {
            File.WriteAllLines(path,
                words.Select(word => word.Form).Distinct().Select(word => JsonSerializer.Serialize(new
                {
                    caseId = "case-" + word, word, writingSystemId = "ws", source = new { citation = "Word list" },
                    expectationRefs = Array.Empty<string>(),
                })).Prepend("{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}"));
        }

        private static string GoldPath(string project) =>
            Path.Combine(Path.GetDirectoryName(project)!, "gold.jsonl");

        private static string NeverPath(string project) =>
            Path.Combine(Path.GetDirectoryName(project)!, "never.jsonl");

        private static FrozenReviewInputs Declare(ProjectLocator project, FrozenReviewInputs inputs, Word[] words)
        {
            ReviewSetBinding Binding(string id, string name, string role, string path) => new(id, name, role, "members",
                "expectations", ReviewWordSetManifestReader.Read(path, role).SourceDigest, []);
            ReviewSetBinding[] sets = [Binding("gold", "Gold", "regression", GoldPath(project.FullFwDataPath))];
            if (words.Any(word => word.Negative))
                sets = [.. sets, Binding("never", "Never", "negative", NeverPath(project.FullFwDataPath))];
            inputs = inputs with
            {
                Sets = [.. sets],
                Cases = inputs.Cases.Select((planned, index) => words[index] switch
                {
                    { Gold: true } => planned with
                        { Memberships = [new ReviewMembership("gold", "case-" + planned.Word, "regression", 1, null, null, [])] },
                    { Negative: true } => planned with
                        { Memberships = [new ReviewMembership("never", "case-" + planned.Word, "negative", 1, null, null, [])] },
                    _ => planned,
                }).ToArray(),
            };
            return inputs with { DeclaredGate = DeclaredTrialGatePolicy.Capture(new ProjectConfigurationReader().Read(project), inputs) };
        }

        private static CorrectnessAssessment Assessment(string id, IEnumerable<AssessedWord?> rows)
        {
            var words = rows.OfType<AssessedWord>().ToArray();
            return new CorrectnessAssessment(id, "pangloss", "none", "1",
                new StoredScope.Trial("all", [], [], TimeSpan.FromSeconds(1), SIL.Motif.Contract.Assess.ParserWorkLimit.Default),
                Selection.Create("cases", words.Select(word => word.Word).Distinct()), "grammar", words);
        }

        private static AssessmentRecord Record(string id, IEnumerable<AssessedWord?> rows)
        {
            var words = rows.OfType<AssessedWord>().ToArray();
            var selection = Selection.Create("cases", words.Select(word => word.Word).Distinct());
            return new AssessmentRecord(id, null, null, "pangloss", AssessmentKind.Correctness.ToStoredKind(), "{}",
                "scope", new AssessmentSubject.Words(selection, "none", "1"), "token", null, null, "grammar", null, null,
                null, "2026-09-24T12:00:00Z", new AssessmentRecordDetails.Words(words));
        }

        private static string Morph(int number, int part) => new Guid(number, (short)part, 0, new byte[8]).ToString("D");

        private static ParseAnalysis Reading(int number) => new([new ParseMorph(Morph(number, 1), Morph(number, 2), null, null)])
        {
            Signature = TrialReadingDeltaTests.Sig(number),
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
        };

        private static ParseAnalysis UnderOtherFeatures(int number)
        {
            var reading = Reading(number);
            return reading with { Signature = new ReadingSignature([reading.Signature!.Morphemes[0] with { FeatureValues = [] }]) };
        }

        private static AssessedWord? Row(Word word, string side)
        {
            if (side == "-") return null;
            if (side == "x") return new AssessedWord(word.Form, "analysed", []);
            ParseAnalysis[] readings = side switch
            {
                "g" => [new([new ParseMorph(null, null, null, null) { GuessedString = "guess" }])
                    { MorphemeAcceptance = [ReadingAcceptance.Guessed] }],
                "u" => [Reading(1) with { Signature = null, MorphemeAcceptance = [ReadingAcceptance.Unresolved] }],
                _ => [.. side.Where(mark => mark == 'f' || char.IsAsciiDigit(mark))
                    .Select(mark => mark == 'f' ? UnderOtherFeatures(1) : Reading(mark - '0'))],
            };
            var outcome = side switch
            {
                "c" => "capped", "t" => "timed-out", "m" => "memory-capped", "k" => "skipped", "r" => "skipped", "n" => "no-analysis",
                _ => "analysed",
            };
            var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word.Form, 1, side is "c" or "m", side == "t",
                side == "r", readings, []);
            var approved = word.Gold ? new[] { Reading(word.Form == "steady" ? 9 : 1).Morphs[0] } : [];
            return new AssessedWord(word.Form, outcome, [])
            {
                Morphology = evidence,
                IsIncomplete = side is "c" or "t" or "m" or "k",
                Correctness = MorphologyCorrectness.Compare(evidence,
                    [.. approved.Select(morph => new ApprovedMorphology([new(morph.Form, morph.Msa, null, [])]))]),
            };
        }
    }
}
