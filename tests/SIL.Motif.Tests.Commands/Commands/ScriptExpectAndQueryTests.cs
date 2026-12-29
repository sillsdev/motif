using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Expectation lists and query word filters resolve non-default vernacular spellings through the Baseline's
/// script word index and refuse unresolved or ambiguous ones as <c>selection.words-unresolved</c>.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class ScriptExpectAndQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private const string DefaultWord = "koba";
    private const string ScriptWord = "слово";
    private const string ScriptOnly = "только";
    private const string UnknownScript = "незнакомо";
    private const string AmbiguousScript = "общее";
    private const string DefaultTag = "qaa-Latn-x-fonipa";
    private const string OtherTag = "qaa-Cyrl-x-script";

    private readonly string _root = MachineScope.UniqueScratch("motif-script-expect-query-");
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();

    private static ScriptWordIndex SyntheticIndex() => new()
    {
        Resolved = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ScriptWord.Normalize(NormalizationForm.FormD)] = DefaultWord.Normalize(NormalizationForm.FormD),
        },
        Unresolved = [ScriptOnly.Normalize(NormalizationForm.FormD)],
        Ambiguous = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [AmbiguousScript.Normalize(NormalizationForm.FormD)] = ["ownera", "ownerb"],
        },
        ScriptCodes = [ScriptWordIndex.UnicodeScriptOf('с')],
    };

    [Fact]
    public void ResolveWordLinesReplacesOnlyTheWordTokenAndPreservesReasonsIdsAndBlanks()
    {
        var index = SyntheticIndex();
        string[] lines =
        [
            "",
            $"{ScriptWord}\treason with\ttab",
            $"{ScriptWord}\tanalysis:1234",
            ScriptWord,
            $"{DefaultWord}\talready default",
        ];

        var outcome = ScriptSpellingLookup.ResolveWordLines(index, lines);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(
        [
            "",
            $"{DefaultWord}\treason with\ttab",
            $"{DefaultWord}\tanalysis:1234",
            DefaultWord,
            $"{DefaultWord}\talready default",
        ], outcome.Value!);
    }

    [Fact]
    public void ResolveWordLinesReturnsOriginalListForEmptyIndex()
    {
        string[] lines = [$"{ScriptOnly}\treason", ScriptWord];

        var outcome = ScriptSpellingLookup.ResolveWordLines(ScriptWordIndex.Empty, lines);

        Assert.True(outcome.Succeeded);
        Assert.Same(lines, outcome.Value);
    }

    [Theory]
    [InlineData(ScriptOnly, "unresolvedWords")]
    [InlineData(UnknownScript, "unresolvedWords")]
    [InlineData(AmbiguousScript, "ambiguousWords")]
    public void ResolveWordLinesRefusesUnresolvedAndAmbiguousTokens(string word, string expectedFact)
    {
        var outcome = ScriptSpellingLookup.ResolveWordLines(SyntheticIndex(), [$"{word}\tmy reason"]);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, outcome.Refusal!.Code);
        Assert.True(outcome.Refusal.Facts.ContainsKey(expectedFact));
    }

    [Fact]
    public void ResolveManifestLinesRewritesOnlyWordAndKeepsSignatureCountAndMalformedRows()
    {
        var index = SyntheticIndex();
        var sig = "\"signature\": [{\"allomorphId\": \"a1\", \"entryId\": \"e1\", \"features\": {}, \"isStem\": true, \"msaId\": \"m1\", \"senseId\": \"s1\"}]";
        var scriptRow = $"{{\"word\": \"{ScriptWord}\", {sig}, \"count\": 2, \"mechanism\": \"reanalysis\"}}";
        var defaultRow = $"{{\"word\": \"{DefaultWord}\", {sig}, \"count\": 1}}";
        var badRow = "{not json";

        var outcome = ScriptSpellingLookup.ResolveManifestLines(index, [scriptRow, defaultRow, badRow]);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(3, outcome.Value!.Count);
        var rewritten = JsonNode.Parse(outcome.Value[0])!.AsObject();
        Assert.Equal(DefaultWord, rewritten["word"]!.GetValue<string>());
        Assert.Equal(2, rewritten["count"]!.GetValue<long>());
        Assert.Equal("reanalysis", rewritten["mechanism"]!.GetValue<string>());
        Assert.Equal("e1", rewritten["signature"]![0]!["entryId"]!.GetValue<string>());
        Assert.Equal(defaultRow, outcome.Value[1]);
        Assert.Equal(badRow, outcome.Value[2]);
    }

    [Theory]
    [InlineData(ScriptOnly, "unresolvedWords")]
    [InlineData(AmbiguousScript, "ambiguousWords")]
    public void ResolveManifestLinesRefusesUnresolvedAndAmbiguousWords(string word, string expectedFact)
    {
        var row = $"{{\"word\": \"{word}\", \"signature\": [{{\"entryId\": \"e1\"}}], \"count\": 1}}";

        var outcome = ScriptSpellingLookup.ResolveManifestLines(SyntheticIndex(), [row]);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, outcome.Refusal!.Code);
        Assert.True(outcome.Refusal.Facts.ContainsKey(expectedFact));
    }

    [Fact]
    public void ResolveWhereWordsResolvesExactPredicatesAndLeavesOthersUntouched()
    {
        var index = SyntheticIndex();

        var eq = ScriptSpellingLookup.ResolveWhereWords(index, $"form is {ScriptWord}", "form");
        Assert.True(eq.Succeeded, eq.Refusal?.Message);
        Assert.Equal($"form is {DefaultWord}", eq.Value);

        var has = ScriptSpellingLookup.ResolveWhereWords(index, $"word has {ScriptWord}", "word");
        Assert.True(has.Succeeded, has.Refusal?.Message);
        Assert.Equal($"word has {DefaultWord}", has.Value);

        var nested = ScriptSpellingLookup.ResolveWhereWords(
            index, $"(form in {ScriptWord},{DefaultWord} and tokens > 2) or form not {ScriptWord}", "form");
        Assert.True(nested.Succeeded, nested.Refusal?.Message);
        Assert.Contains(DefaultWord, nested.Value);
        Assert.DoesNotContain(ScriptWord, nested.Value);

        var regex = $"form matches {ScriptWord}.*";
        Assert.Same(regex, ScriptSpellingLookup.ResolveWhereWords(index, regex, "form").Value);

        var otherCol = $"word is {ScriptWord}";
        Assert.Same(otherCol, ScriptSpellingLookup.ResolveWhereWords(index, otherCol, "form").Value);

        var reading = ScriptSpellingLookup.ResolveWhereWords(index, $"word is {ScriptWord}", "word");
        Assert.True(reading.Succeeded);
        Assert.Equal($"word is {DefaultWord}", reading.Value);

        var exact = $"form is {ScriptWord}";
        Assert.Same(exact, ScriptSpellingLookup.ResolveWhereWords(ScriptWordIndex.Empty, exact, "form").Value);
    }

    [Fact]
    public void ResolveWhereWordsRefusesUnresolvedScriptSpelling()
    {
        var outcome = ScriptSpellingLookup.ResolveWhereWords(SyntheticIndex(), $"form is {ScriptOnly}", "form");

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, outcome.Refusal!.Code);
        Assert.True(outcome.Refusal.Facts.ContainsKey("unresolvedWords"));
    }

    [Fact]
    public void DeclaredReadingChangesResolveWithJudgesScriptExpectationsAgainstDefaultRows()
    {
        Directory.CreateDirectory(_root);
        var lossFile = Path.Combine(_root, "loss.txt");
        var goldFile = Path.Combine(_root, "gold.txt");
        File.WriteAllText(lossFile, ScriptWord + "\n", Encoding.UTF8);
        File.WriteAllText(goldFile, $"{ScriptWord}\tintentional second reading\n", Encoding.UTF8);

        var (declared, problem, refusal) = DeclaredReadingChanges.Read(lossFile, null, goldFile);
        Assert.Null(problem);
        Assert.Null(refusal);

        var resolved = declared!.ResolveWith(SyntheticIndex());
        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        Assert.Contains(DefaultWord.Normalize(NormalizationForm.FormD), resolved.Value!.AllDeclaredKeys());

        var judged = resolved.Value.Judge([(DefaultWord, 5L, BaselineSet.Lost)]);
        Assert.True(judged["met"]!.GetValue<bool>());
        Assert.Equal(0, judged["undeclared"]!.GetValue<long>());
    }

    [Fact]
    public void DeclaredReadingChangesResolveWithRefusesUnresolvedScriptWord()
    {
        Directory.CreateDirectory(_root);
        var lossFile = Path.Combine(_root, "loss.txt");
        File.WriteAllText(lossFile, ScriptOnly + "\n", Encoding.UTF8);

        var (declared, _, _) = DeclaredReadingChanges.Read(lossFile, null, null);
        var resolved = declared!.ResolveWith(SyntheticIndex());

        Assert.False(resolved.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, resolved.Refusal!.Code);
    }

    [Fact]
    public void ReadIndexOpensNoCopyForSingleVernacularOrSummaryWithScriptWords()
    {
        var single = Capture(withScript: false);
        ScriptSpellingLookup.CopiesOpened = 0;
        var emptyIndex = ScriptSpellingLookup.ReadIndex(single);
        Assert.True(emptyIndex.IsEmpty);
        Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);

        var multi = Capture(withScript: true);
        ScriptSpellingLookup.CopiesOpened = 0;
        var index = ScriptSpellingLookup.ReadIndex(multi);
        Assert.False(index.IsEmpty);
        Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);
        Assert.Equal(DefaultWord.Normalize(NormalizationForm.FormD),
            index.Resolved[ScriptWord.Normalize(NormalizationForm.FormD)]);
    }

    [Fact]
    public void WordsSubjectResolvesScriptWhereAndExpectLossAndRefusesUnresolved()
    {
        var path = Capture(withScript: true);
        Directory.CreateDirectory(_root);
        var corpus = Path.Combine(_root, "corpus.txt");
        var lossFile = Path.Combine(_root, "loss.txt");
        var badLossFile = Path.Combine(_root, "bad-loss.txt");
        File.WriteAllText(corpus, DefaultWord + "\n", Encoding.UTF8);
        File.WriteAllText(lossFile, ScriptWord + "\n", Encoding.UTF8);
        File.WriteAllText(badLossFile, ScriptOnly + "\n", Encoding.UTF8);

        CorpusFormsRequest? seen = null;
        CommandOutcome<CorpusFormsResponse> FakeEngine(CorpusFormsRequest req)
        {
            seen = req;
            return CommandOutcome<CorpusFormsResponse>.Success(new CorpusFormsResponse(
                "motif.corpus.forms.v1", new CorpusSummary(corpus, 1, 1, "word", false), req.Where, 0, [], null));
        }

        var actor = Actor.Person("cli:test");
        var okWhere = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            Where = $"form is {ScriptWord}",
        }, null, actor, CancellationToken.None, engine: FakeEngine);
        Assert.True(okWhere.Succeeded, okWhere.Refusal?.Message);
        Assert.Equal($"form in {ScriptWord},{DefaultWord}".Normalize(NormalizationForm.FormD),
            seen!.Where!.Normalize(NormalizationForm.FormD));

        var badWhere = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            Where = $"form is {ScriptOnly}",
        }, null, actor, CancellationToken.None, engine: FakeEngine);
        Assert.False(badWhere.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, badWhere.Refusal!.Code);

        var okExpect = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            At = "baseline",
            Vs = "baseline",
            ExpectLoss = lossFile,
        }, null, actor, CancellationToken.None, engine: FakeEngine);
        Assert.True(okExpect.Succeeded, okExpect.Refusal?.Message);
        Assert.Contains(DefaultWord.Normalize(NormalizationForm.FormD), seen!.ExplicitWords!);

        var badExpect = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            At = "baseline",
            Vs = "baseline",
            ExpectLoss = badLossFile,
        }, null, actor, CancellationToken.None, engine: FakeEngine);
        Assert.False(badExpect.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, badExpect.Refusal!.Code);

        var changedFile = Path.Combine(_root, "changed.txt");
        var goldFile = Path.Combine(_root, "gold.txt");
        var badGoldFile = Path.Combine(_root, "bad-gold.txt");
        File.WriteAllText(changedFile, ScriptWord + "\n", Encoding.UTF8);
        File.WriteAllText(goldFile, $"{ScriptWord}\tintentional\n", Encoding.UTF8);
        File.WriteAllText(badGoldFile, $"{ScriptOnly}\tintentional\n", Encoding.UTF8);

        var okChanged = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            At = "baseline",
            Vs = "baseline",
            ExpectChanged = changedFile,
            ExpectGoldDoubled = goldFile,
        }, null, actor, CancellationToken.None, engine: FakeEngine);
        Assert.True(okChanged.Succeeded, okChanged.Refusal?.Message);
        Assert.Contains(DefaultWord.Normalize(NormalizationForm.FormD), seen!.ExplicitWords!);

        var badGold = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            At = "baseline",
            Vs = "baseline",
            ExpectGoldDoubled = badGoldFile,
        }, null, actor, CancellationToken.None, engine: FakeEngine);
        Assert.False(badGold.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, badGold.Refusal!.Code);
    }

    [Theory]
    [InlineData(ScriptWord)]
    [InlineData(DefaultWord)]
    public void AFormFilterStillMatchesAWordListWrittenAsTheFilterNamesIt(string spelling)
    {
        var path = Capture(withScript: true);
        var corpus = Path.Combine(_root, "script-corpus.txt");
        File.WriteAllText(corpus, spelling + "\n", Encoding.UTF8);

        var outcome = WordsSubject.Run(new SubjectQueryRequest(path, "words")
        {
            In = "file:" + corpus,
            Where = $"form is {ScriptWord}",
        }, null, Actor.Person("cli:test"), CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var row = Assert.Single(outcome.Value!["rows"]!.AsArray())!;
        Assert.Equal(spelling.Normalize(NormalizationForm.FormC), row["form"]!.GetValue<string>().Normalize(NormalizationForm.FormC));
    }

    [Fact]
    public void ALookupOpensACopyForAScriptWritingSystemThatIsNotCurrent()
    {
        var path = Capture(withScript: true, scriptIsCurrent: false);
        using var db = ProjectMotifDatabase.Open(path);

        using var copy = ScriptSpellingLookup.OpenIfNeeded(db, db.Project, path);

        Assert.Equal(DefaultWord.Normalize(NormalizationForm.FormD), ScriptSpellingLookup.Resolve(copy, ScriptWord).Word);
    }

    [Fact]
    public async Task ReadIndexSkipsCopyForSameScriptMultiVernacularBaselineAndFallsBackForLegacySummary()
    {
        var sameScript = Capture(withScript: true, otherTag: "qaa-Latn-x-alt");
        using (var db = ProjectMotifDatabase.Open(sameScript))
        {
            var wsKey = ProjectWorkspaceKey.Compute(db.Project);
            var evidence = new BaselineRepository(db).GetCurrentEvidence(wsKey)!;
            Assert.Null(evidence.Summary.ScriptWords);
            Assert.True(evidence.Summary.ScriptWordsScanned);
        }

        ScriptSpellingLookup.CopiesOpened = 0;
        var empty = ScriptSpellingLookup.ReadIndex(sameScript);
        Assert.True(empty.IsEmpty);
        Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);

        var legacy = Capture(withScript: true);
        using (var db = ProjectMotifDatabase.Open(legacy))
        {
            var wsKey = ProjectWorkspaceKey.Compute(db.Project);
            var evidence = new BaselineRepository(db).GetCurrentEvidence(wsKey)!;
            var stripped = evidence.Summary with { ScriptWords = null, ScriptWordsScanned = false };
            using (var connection = db.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE BaselineSummaries SET SummaryJson = $json WHERE ProjectKey = $key;";
                command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(stripped));
                command.Parameters.AddWithValue("$key", wsKey);
                command.ExecuteNonQuery();
            }

            var proposal = CanonicalId.Mint("proposal/");
            const string jobId = "job/cap-only";
            using (var connection = db.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
                command.Parameters.AddWithValue("$id", proposal.Value);
                command.ExecuteNonQuery();
            }
            var inputs = new FrozenReviewInputs(wsKey, proposal.Value, "scope", "manifest", null, [], [],
                [new ReviewPlannedCase("case-koba", "word-key", DefaultWord, "ws", null, [], [])]);
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken(wsKey, digest, "v1", "2026-01-01T00:00:00Z", digest);
            var reference = ReviewInputArtifacts.Store(db, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
            var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = proposal.Value, operations = Array.Empty<object>() });
            var input = new TrialJobInput(StoredProposalRevision.Content(db, proposalJson), null, ReviewInputs: reference);
            var resultJson = JsonSerializer.Serialize(new { build = TrialBuildCheck.Running(null) }, MotifJson.CreateOptions());
            var jobs = new JobRepository(db);
            jobs.Create(jobId, wsKey, "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            jobs.Transition(jobId, JobStatus.Running);
            jobs.Transition(jobId, JobStatus.Completed, resultJson);
            var row = new ParseWordEvidence("pangloss.parse-analysis", 0, DefaultWord, 0, false, true, false, [], []);
            var ledger = TrialReviewEvidence.Interrupt(new TrialReviewLedger(jobId, reference, [new("case-koba", DefaultWord, "analysed", row)], [], []),
                inputs, "after", "cancelled");
            await new TrialReviewPublisher(db).PublishAsync(new ReviewPublishRequest(jobId), ledger, CancellationToken.None);

            ScriptSpellingLookup.CopiesOpened = 0;
            var capOnly = TrialReadingDelta.Check(
                new ReadTrialDeltaRequest(legacy, JobId: jobId),
                new TrialExpectations(MaxDoubled: 0),
                Actor.Person("cli:test"));
            Assert.NotEqual(RefusalCodes.SelectionWordsUnresolved, capOnly.Refusal?.Code);
            Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);

            ScriptSpellingLookup.CopiesOpened = 0;
            var fallback = ScriptSpellingLookup.ReadIndex(db, db.Project);
            Assert.False(fallback.IsEmpty);
            Assert.Equal(1, ScriptSpellingLookup.CopiesOpened);
            Assert.Equal(DefaultWord.Normalize(NormalizationForm.FormD),
                fallback.Resolved[ScriptWord.Normalize(NormalizationForm.FormD)]);
        }
    }

    [Fact]
    public void GuideAndReadingsSubjectsResolveScriptWordAndRefuseUnresolved()
    {
        var path = Capture(withScript: true, seedGuideWord: true);
        var actor = Actor.Person("cli:test");

        var guideOk = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "guide")
        {
            Where = $"word is {ScriptWord}",
            Select = "number,word",
        }, actor);
        Assert.True(guideOk.Succeeded, guideOk.Refusal?.Message);
        Assert.Equal("GDR-WORD", Assert.Single(guideOk.Value!["rows"]!.AsArray())!["number"]!.GetValue<string>());

        var guideHasOk = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "guide")
        {
            Where = $"word has {ScriptWord}",
            Select = "number,word",
        }, actor);
        Assert.True(guideHasOk.Succeeded, guideHasOk.Refusal?.Message);
        Assert.Equal("GDR-WORD", Assert.Single(guideHasOk.Value!["rows"]!.AsArray())!["number"]!.GetValue<string>());

        var guideBad = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "guide")
        {
            Where = $"word is {ScriptOnly}",
        }, actor);
        Assert.False(guideBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, guideBad.Refusal!.Code);

        var guideHasBad = SubjectQueryCommand.Run(new SubjectQueryRequest(path, "guide")
        {
            Where = $"word has {ScriptOnly}",
        }, actor);
        Assert.False(guideHasBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, guideHasBad.Refusal!.Code);

        var readingsOk = ReadingsSubject.Run(new SubjectQueryRequest(path, "readings")
        {
            In = "trial:job-none",
            Where = $"word is {ScriptWord}",
        }, new SubjectQuery("readings", $"word is {ScriptWord}"), null, actor);
        Assert.False(readingsOk.Succeeded);
        Assert.NotEqual(RefusalCodes.SelectionWordsUnresolved, readingsOk.Refusal!.Code);

        var readingsBad = ReadingsSubject.Run(new SubjectQueryRequest(path, "readings")
        {
            In = "trial:job-none",
            Where = $"word is {ScriptOnly}",
        }, new SubjectQuery("readings", $"word is {ScriptOnly}"), null, actor);
        Assert.False(readingsBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, readingsBad.Refusal!.Code);
    }

    [Fact]
    public void ReportCommandsResolvesScriptWordIntoSelectionWordsAndRefusesUnresolved()
    {
        var path = Capture(withScript: true);
        var actor = Actor.Person("cli:test");
        const string assessmentId = "assess-script-report";
        using (var db = ProjectMotifDatabase.Open(path))
        {
            var record = new NewAssessmentRecord(
                AssessmentId: assessmentId,
                ProposalId: null,
                ProposalIntentDigest: null,
                Assessor: "pangloss",
                Kind: AssessmentKind.Correctness.ToStoredKind(),
                ScopeJson: "{}",
                ScopeDigest: "sha256:scope",
                Subject: new AssessmentSubject.Words(Selection.Create("Default", [DefaultWord, "other"]), "whitespace", "1"),
                BaselineToken: "token",
                OutcomeDigest: "sha256:outcome",
                SemanticDigest: "sha256:semantic",
                GrammarSourceSha256: "sha256:grammar",
                ModelFingerprint: "fingerprint",
                Pipeline: "pipeline",
                DiagnosticCount: 0,
                Material: new AssessmentRecordMaterial.Words([
                    new AssessedWord(DefaultWord, "analysed", [])
                    {
                        Correctness = new WordCorrectness(0, 0, "matched", [], []),
                        Morphology = new ParseWordEvidence("pangloss.parse-analysis", 0, DefaultWord, 0, false, true, false, [], []),
                    },
                    new AssessedWord("other", "analysed", [])
                    {
                        Correctness = new WordCorrectness(0, 0, "matched", [], []),
                        Morphology = new ParseWordEvidence("pangloss.parse-analysis", 0, "other", 0, false, true, false, [], []),
                    },
                ]),
                SavedUtc: "2026-12-26T00:00:00Z");
            new AssessmentRepository(db).Record(record);
        }

        var ok = ReportCommands.Produce(
            new ProduceReportRequest(path, "1.0.0", assessmentId, "correctness", $" {ScriptWord} ", null, null, false), actor);
        Assert.True(ok.Succeeded, ok.Refusal?.Message);
        Assert.Equal([DefaultWord], ok.Value!.SelectionWords);
        Assert.Contains(DefaultWord, ok.Value.Text);

        var bad = ReportCommands.Produce(
            new ProduceReportRequest(path, "1.0.0", assessmentId, "correctness", ScriptOnly, null, null, false), actor);
        Assert.False(bad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, bad.Refusal!.Code);
    }

    [Fact]
    public void WordContextDifferenceTraceAndWhyLostResolveOrRefuseScriptWords()
    {
        var path = Capture(withScript: true);

        var contextOk = WordContextQuery.Query(new WordContextRequest(path, ScriptWord));
        Assert.True(contextOk.Succeeded, contextOk.Refusal?.Message);
        Assert.Equal(DefaultWord.Normalize(NormalizationForm.FormD), contextOk.Value!.Word);

        var contextBad = WordContextQuery.Query(new WordContextRequest(path, ScriptOnly));
        Assert.False(contextBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, contextBad.Refusal!.Code);

        var diffOk = ProposalDifferenceCommands.ProduceRead(
            new ProposalDifferenceProduceRequest(path, "not-a-proposal", Guid.NewGuid().ToString("D"), Word: ScriptWord),
            ProposalDifferenceReferences.Human);
        Assert.False(diffOk.Succeeded);
        Assert.Equal("difference.invalid-proposal", diffOk.Refusal!.Code);

        var diffBad = ProposalDifferenceCommands.ProduceRead(
            new ProposalDifferenceProduceRequest(path, "not-a-proposal", Guid.NewGuid().ToString("D"), Word: ScriptOnly),
            ProposalDifferenceReferences.Human);
        Assert.False(diffBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, diffBad.Refusal!.Code);

        var invoker = new RecordingInvoker();
        RejectionTraceQuery.Parse(new ParseTraceRequest(path, ScriptWord), invoker, CancellationToken.None);
        Assert.Equal([DefaultWord], invoker.Words);

        invoker.Words.Clear();
        var traceBad = RejectionTraceQuery.Parse(new ParseTraceRequest(path, ScriptOnly), invoker, CancellationToken.None);
        Assert.False(traceBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, traceBad.Refusal!.Code);
        Assert.Empty(invoker.Words);

        var proposalId = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var whyLostOk = WhyLostQuery.Compare(new WhyLostRequest(path, ScriptWord, proposalId), invoker, CancellationToken.None);
        Assert.False(whyLostOk.Succeeded);
        Assert.NotEqual(RefusalCodes.SelectionWordsUnresolved, whyLostOk.Refusal!.Code);

        var whyLostBad = WhyLostQuery.Compare(new WhyLostRequest(path, ScriptOnly, proposalId), invoker, CancellationToken.None);
        Assert.False(whyLostBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, whyLostBad.Refusal!.Code);
        Assert.Empty(invoker.Words);
    }

    [Fact]
    public void TrialWorkflowResolvesScriptSpellingsInEveryExpectList()
    {
        var path = Capture(withScript: true);
        var request = new EnqueueTrialRequest(path, "1.0.0", CanonicalId.FromGuid(Guid.NewGuid()).Value, "all")
        {
            ExpectedLosses = [$"{ScriptWord}\tanalysis:1"],
            ExpectedGoldDoubled = [$"{ScriptWord}\treason"],
            ExpectedCapped = [ScriptWord],
            ExpectedGain = [ScriptWord],
            ExpectedOpen = [$"{ScriptWord}\tstill open"],
        };

        var resolved = TrialWorkflow.ResolveExpectations(request);
        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        Assert.Equal([$"{DefaultWord}\tanalysis:1"], resolved.Value!.ExpectedLosses);
        Assert.Equal([$"{DefaultWord}\treason"], resolved.Value.ExpectedGoldDoubled);
        Assert.Equal([DefaultWord], resolved.Value.ExpectedCapped);
        Assert.Equal([DefaultWord], resolved.Value.ExpectedGain);
        Assert.Equal([$"{DefaultWord}\tstill open"], resolved.Value.ExpectedOpen);
    }

    [Fact]
    public async Task TrialReviewCommandsReadAndProduceResolveScriptWordsAndRefuseUnresolved()
    {
        var path = Capture(withScript: true);
        var proposal = CanonicalId.Mint("proposal/");
        const string jobId = "job/script-review";
        using var db = ProjectMotifDatabase.Open(path);
        var wsKey = ProjectWorkspaceKey.Compute(db.Project);
        using (var connection = db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
            command.Parameters.AddWithValue("$id", proposal.Value);
            command.ExecuteNonQuery();
        }
        var inputs = new FrozenReviewInputs(wsKey, proposal.Value, "scope", "manifest", null, [], [],
            [new ReviewPlannedCase("case-koba", "word-key", DefaultWord, "ws", null, [], [])]);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken(wsKey, digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(db, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(db, proposalJson), null, ReviewInputs: reference);
        var resultJson = JsonSerializer.Serialize(new { build = TrialBuildCheck.Running(null) }, MotifJson.CreateOptions());
        new JobRepository(db).RecordInterrupted(jobId, wsKey, "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            resultJson, "2026-01-01T00:00:00Z", JobStatus.Failed);
        var row = new ParseWordEvidence("pangloss.parse-analysis", 0, DefaultWord, 0, false, true, false, [], []);
        var ledger = TrialReviewEvidence.Interrupt(new TrialReviewLedger(jobId, reference, [new("case-koba", DefaultWord, "timed-out", row)], [], []),
            inputs, "after", "cancelled");
        var reportId = await new TrialReviewPublisher(db).PublishAsync(new ReviewPublishRequest(jobId), ledger, CancellationToken.None);

        var commands = new TrialReviewCommands(db);
        var readOk = commands.Read(new ReviewReadRequest(wsKey, proposal.Value, ReportId: reportId.Value, Word: ScriptWord));
        Assert.True(readOk.Succeeded, readOk.Refusal?.Message);
        Assert.Equal("case-koba", Assert.IsType<AvailableTrialResult>(readOk.Value).Report.Word!.Row.CaseKey);

        var readBad = commands.Read(new ReviewReadRequest(wsKey, proposal.Value, ReportId: reportId.Value, Word: ScriptOnly));
        Assert.False(readBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, readBad.Refusal!.Code);

        CommandOutcome<TrialReviewResult> produceBad;
        using (FakeParser.Nowhere())
            produceBad = await commands.ProduceAsync(new ReviewProduceRequest(
                wsKey, proposal.Value, jobId, null, ExpectedLosses: [ScriptOnly], DeclaredBy: "cli:test"));
        Assert.False(produceBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, produceBad.Refusal!.Code);

        var produceOk = await commands.ProduceAsync(new ReviewProduceRequest(
            wsKey, proposal.Value, jobId, null, ExpectedLosses: [ScriptWord], DeclaredBy: "cli:test"));
        Assert.True(produceOk.Succeeded, produceOk.Refusal?.Message);
    }

    [Theory]
    [InlineData("loss")]
    [InlineData("gold")]
    [InlineData("capped")]
    [InlineData("gain")]
    [InlineData("open")]
    public void TrialWorkflowRefusesUnresolvedScriptSpellingInEveryExpectList(string flag)
    {
        var path = Capture(withScript: true);
        var request = new EnqueueTrialRequest(path, "1.0.0", CanonicalId.FromGuid(Guid.NewGuid()).Value, "all")
        {
            ExpectedLosses = flag == "loss" ? [ScriptOnly] : null,
            ExpectedGoldDoubled = flag == "gold" ? [$"{ScriptOnly}\treason"] : null,
            ExpectedCapped = flag == "capped" ? [ScriptOnly] : null,
            ExpectedGain = flag == "gain" ? [ScriptOnly] : null,
            ExpectedOpen = flag == "open" ? [$"{ScriptOnly}\treason"] : null,
        };

        var outcome = TrialWorkflow.Enqueue(request, Path.Combine(_root, "managed"), parserPath: null,
            BaselineMode.Required, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, outcome.Refusal!.Code);
    }

    private string Capture(bool withScript, string otherTag = OtherTag, bool seedGuideWord = false,
        bool scriptIsCurrent = true)
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            Guid? seededWordformId = null;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var systems = cache.ServiceLocator.WritingSystems;
                if (!withScript)
                {
                    foreach (var other in systems.VernacularWritingSystems.Where(ws => ws.Handle != cache.DefaultVernWs).ToArray())
                    {
                        systems.CurrentVernacularWritingSystems.Remove(other);
                        systems.VernacularWritingSystems.Remove(other);
                    }
                }
                else
                {
                    foreach (var other in systems.VernacularWritingSystems.Where(ws => ws.Handle != cache.DefaultVernWs).ToArray())
                    {
                        systems.CurrentVernacularWritingSystems.Remove(other);
                        systems.VernacularWritingSystems.Remove(other);
                    }
                    systems.DefaultVernacularWritingSystem.Script = new ScriptSubtag("Latn");
                    cache.ServiceLocator.WritingSystemManager.GetOrSet(otherTag, out var scriptWs);
                    systems.VernacularWritingSystems.Add(scriptWs);
                    if (scriptIsCurrent) systems.CurrentVernacularWritingSystems.Add(scriptWs);
                    if (otherTag == OtherTag)
                    {
                        var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                        var both = factory.Create(TsStringUtils.MakeString(DefaultWord, cache.DefaultVernWs));
                        both.Form.set_String(scriptWs.Handle, ScriptWord);
                        seededWordformId = both.Guid;
                        factory.Create(TsStringUtils.MakeString(ScriptOnly, scriptWs.Handle));
                        foreach (var owner in new[] { "ownera", "ownerb" })
                            factory.Create(TsStringUtils.MakeString(owner, cache.DefaultVernWs)).Form.set_String(scriptWs.Handle, AmbiguousScript);
                    }
                }
            });
            if (seedGuideWord && seededWordformId is { } wordId)
            {
                SeededGdrs.Seed(cache);
                SeededGdrs.SeedLinkedRecord(cache, "GDR-WORD", wordId);
            }
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, Guid.NewGuid().ToString("N")));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    private sealed class RecordingInvoker : IPanGlossInvoker
    {
        public List<string> Words { get; } = [];

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.RejectionTrace trace) Words.Add(trace.Word);
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Refused(1, string.Empty, string.Empty, "test"));
        }
    }

    public void Dispose()
    {
        _parser?.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
