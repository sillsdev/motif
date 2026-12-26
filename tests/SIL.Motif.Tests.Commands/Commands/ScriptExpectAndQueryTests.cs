using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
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
        Assert.Equal($"form is {DefaultWord}", seen!.Where);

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
    }

    [Fact]
    public void ReadingsSubjectRefusesUnresolvedScriptWordFilter()
    {
        var path = Capture(withScript: true);

        var outcome = ReadingsSubject.Run(new SubjectQueryRequest(path, "readings")
        {
            In = "trial:job-none",
            Where = $"word is {ScriptOnly}",
        }, new SubjectQuery("readings", $"word is {ScriptOnly}"), null, Actor.Person("cli:test"));

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, outcome.Refusal!.Code);
    }

    [Fact]
    public void WordContextReportDifferenceTraceAndWhyLostResolveOrRefuseScriptWords()
    {
        var path = Capture(withScript: true);
        var actor = Actor.Person("cli:test");

        var contextOk = WordContextQuery.Query(new WordContextRequest(path, ScriptWord));
        Assert.True(contextOk.Succeeded, contextOk.Refusal?.Message);
        Assert.Equal(DefaultWord.Normalize(NormalizationForm.FormD), contextOk.Value!.Word);

        var contextBad = WordContextQuery.Query(new WordContextRequest(path, ScriptOnly));
        Assert.False(contextBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, contextBad.Refusal!.Code);

        var reportBad = ReportCommands.Produce(
            new ProduceReportRequest(path, "1.0.0", "missing-id", "coverage", ScriptOnly, null, null, false), actor);
        Assert.False(reportBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, reportBad.Refusal!.Code);

        var diffBad = ProposalDifferenceCommands.ProduceRead(
            new ProposalDifferenceProduceRequest(path, "not-a-proposal", Guid.NewGuid().ToString("D"), Word: ScriptOnly),
            ProposalDifferenceReferences.Human);
        Assert.False(diffBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, diffBad.Refusal!.Code);

        var invoker = new RecordingInvoker();
        var traceBad = RejectionTraceQuery.Parse(new ParseTraceRequest(path, ScriptOnly), invoker, CancellationToken.None);
        Assert.False(traceBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, traceBad.Refusal!.Code);
        Assert.Empty(invoker.Words);

        var whyLostBad = WhyLostQuery.Compare(new WhyLostRequest(path, ScriptOnly, CanonicalId.FromGuid(Guid.NewGuid()).Value), invoker, CancellationToken.None);
        Assert.False(whyLostBad.Succeeded);
        Assert.Equal(RefusalCodes.SelectionWordsUnresolved, whyLostBad.Refusal!.Code);
        Assert.Empty(invoker.Words);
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

    private string Capture(bool withScript)
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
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
                    systems.DefaultVernacularWritingSystem.Script = new ScriptSubtag("Latn");
                    cache.ServiceLocator.WritingSystemManager.GetOrSet(OtherTag, out var scriptWs);
                    systems.VernacularWritingSystems.Add(scriptWs);
                    systems.CurrentVernacularWritingSystems.Add(scriptWs);
                    var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                    var both = factory.Create(TsStringUtils.MakeString(DefaultWord, cache.DefaultVernWs));
                    both.Form.set_String(scriptWs.Handle, ScriptWord);
                    factory.Create(TsStringUtils.MakeString(ScriptOnly, scriptWs.Handle));
                    foreach (var owner in new[] { "ownera", "ownerb" })
                        factory.Create(TsStringUtils.MakeString(owner, cache.DefaultVernWs)).Form.set_String(scriptWs.Handle, AmbiguousScript);
                }
            });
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
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
