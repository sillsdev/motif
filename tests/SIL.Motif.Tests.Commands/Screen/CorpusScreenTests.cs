using System.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Screen;

/// <summary>
/// The screen of a real file-backed project whose Text holds kaonan (3 tokens), baha (1), bahaan (2), lisan (1) and Lisan (1),
/// parsed by a recorded builder, and the summary it stores.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class CorpusScreenTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _cache = Directory.CreateTempSubdirectory("screen-cache").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cache, true); } catch (IOException) { }
    }

    // kaonan and bahaan parse, baha has no reading, lisan hits the work limit, Lisan cannot be segmented.
    private sealed class RecordedBuilder : IRealizesIndexBuilder
    {
        public int Builds { get; private set; }

        public string Identity => "recorded-parser-build-0001";

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            var lines = new StringBuilder();
            foreach (var word in words)
            {
                var flags = word switch { "lisan" => ",\"capped\":true", "Lisan" => ",\"invalidShape\":true", _ => "" };
                var analyses = word is "kaonan" or "bahaan" or "lisan" ? "[{\"morphs\":[{\"form\":\"f\",\"msa\":\"m\"}]}]" : "[]";
                lines.Append($"{{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":\"{word}\"{flags},\"analyses\":{analyses}}}\n");
            }
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-screen").FullName, "analyses.jsonl");
            File.WriteAllText(path, lines.ToString());
            return path;
        }
    }

    private CommandOutcome<CorpusScreenResult> Screen(string project, RecordedBuilder builder, bool noWait = false) =>
        CorpusScreen.Screen(new CorpusScreenRequest(project, noWait), default, _ => { }, () => new FullParseScreenSource(builder, _cache));

    [Fact]
    public void ScreensEveryWordTypeOfTheTextsAndCountsTypesAndTokens()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var outcome = Screen(project, new RecordedBuilder());

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var summary = outcome.Value!.Summary;
        Assert.Equal(["Lisan", "baha", "bahaan", "kaonan", "lisan"], outcome.Value.Rows.Select(row => row.Word));
        Assert.Equal((2, 1, 2), (summary.Types.MayParse, summary.Types.CannotParse, summary.Types.Undecided));
        Assert.Equal((5, 1, 2), (summary.Tokens.MayParse, summary.Tokens.CannotParse, summary.Tokens.Undecided));
        Assert.Equal([("capped", 1L, 1L), ("unsegmentable", 1L, 1L)], summary.UndecidedByReason.Select(item => (item.Reason, item.Types, item.Tokens)));
        Assert.Equal(2, summary.Bands.Single(band => band.Band == "2-4").Types.MayParse);
        Assert.Equal(3, summary.Bands.Single(band => band.Band == "1").Types.Undecided + summary.Bands.Single(band => band.Band == "1").Types.CannotParse);
        Assert.Equal("interim: full parse", summary.Backend);
        Assert.Equal("parse-input-digest", summary.Grammar.Kind);
        Assert.False(summary.Reused);
        Assert.DoesNotContain("cover", summary.Statement, StringComparison.OrdinalIgnoreCase);
    }

    private static string Listed(params (string Form, int Count)[] rows) => "form\tcount\n" + string.Concat(rows.Select(row => row.Form + "\t" + row.Count + "\n"));

    private static void AddWordList(string project, string file, string text)
    {
        var folder = Path.Combine(Path.GetDirectoryName(project)!, "corpora");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, file), text);
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadCache(project))
        {
            SIL.Motif.Tests.Scripture.SeededSourceList.AddList(cache,
                new SIL.Motif.Tests.Scripture.SeededSourceList.Item("L1", "Listed", "", "word-list", null, null, file));
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
        }
        var root = Directory.CreateTempSubdirectory("screen-baseline").FullName;
        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand
            .Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(project), root).Succeeded);
    }

    [Fact]
    public void ARegisteredSourceIsScreenedInPlaceOfTheTextsAndTheNotesSaySo()
    {
        var project = GroupCorpusFixture.Create(pristine);
        AddWordList(project, "listed.tsv", Listed(("bahaan", 7), ("kaonan", 2)));

        var outcome = Screen(project, new RecordedBuilder());

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["bahaan", "kaonan"], outcome.Value!.Rows.Select(row => row.Word));
        Assert.Equal(9, outcome.Value.Summary.Tokens.MayParse);
        Assert.Contains(outcome.Value.Summary.Notes, note => note.StartsWith("corpus: ") && note.EndsWith("listed.tsv (from Sources: L1)"));
    }

    [Fact]
    public void AGivenCorpusWinsOverTheRegisteredSource()
    {
        var project = GroupCorpusFixture.Create(pristine);
        AddWordList(project, "gone.tsv", Listed(("zzz", 1)));
        var given = Path.Combine(Path.GetDirectoryName(project)!, "given.tsv");
        File.WriteAllText(given, Listed(("baha", 4)));

        var outcome = CorpusScreen.Screen(new CorpusScreenRequest(project, CorpusPath: given), default, _ => { },
            () => new FullParseScreenSource(new RecordedBuilder(), _cache));

        Assert.Equal(["baha"], outcome.Value!.Rows.Select(row => row.Word));
    }

    [Fact]
    public void AnUnchangedGrammarAndCorpusReuseTheCachedParse()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var builder = new RecordedBuilder();
        var first = Screen(project, builder).Value!.Summary;
        var second = Screen(project, builder).Value!.Summary;

        Assert.Equal(1, builder.Builds);
        Assert.False(first.Reused);
        Assert.True(second.Reused);
        Assert.Equal(first.Types, second.Types);
        Assert.Equal(first.CorpusDigest, second.CorpusDigest);
        Assert.Equal(first.Grammar, second.Grammar);
    }

    [Fact]
    public void TheSummaryIsStoredAndReadsBackIdentically()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var summary = Screen(project, new RecordedBuilder()).Value!.Summary;

        var latest = CorpusScreen.Latest(project);
        Assert.True(latest.Succeeded, latest.Refusal?.Message);
        var stored = latest.Value!;
        Assert.Equal(summary.Statement, stored.Statement);
        Assert.Equal(summary.Types, stored.Types);
        Assert.Equal(summary.Tokens, stored.Tokens);
        Assert.Equal(summary.UndecidedByReason, stored.UndecidedByReason);
        Assert.Equal(summary.Bands.Select(band => (band.Band, band.Types, band.Tokens)), stored.Bands.Select(band => (band.Band, band.Types, band.Tokens)));
        Assert.Equal((summary.Backend, summary.Grammar, summary.CorpusDigest, summary.ParserIdentity, summary.TakenUtc),
            (stored.Backend, stored.Grammar, stored.CorpusDigest, stored.ParserIdentity, stored.TakenUtc));
    }

    [Fact]
    public void ARepeatedScreenOfTheSameIdentityReplacesTheStoredRowAndAChangedCorpusAddsOne()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var builder = new RecordedBuilder();
        Screen(project, builder);
        Screen(project, builder);
        Assert.Single(CorpusScreen.History(project).Value!);

        GroupCorpusFixture.AddBahaStem(project);
        var changed = Screen(project, builder).Value!.Summary;
        var history = CorpusScreen.History(project).Value!;
        Assert.Equal(changed.Grammar.Digest, history[0].Grammar.Digest);
        Assert.Equal(2, history.Count);
        Assert.NotEqual(history[0].Grammar.Digest, history[1].Grammar.Digest);
    }

    [Fact]
    public void AProjectNeverScreenedHasNoLatestSummary()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var latest = CorpusScreen.Latest(project);
        Assert.True(latest.Succeeded, latest.Refusal?.Message);
        Assert.Null(latest.Value);
    }

    [Fact]
    public void ScreeningNeverChangesTheProjectFile()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var before = File.ReadAllBytes(project);
        Assert.True(Screen(project, new RecordedBuilder()).Succeeded);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Fact]
    public void AFailedParseIsRefusedWithTheParseIndexCode()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var outcome = CorpusScreen.Screen(new CorpusScreenRequest(project), default, _ => { }, () => new FailingSource());
        Assert.Equal(RefusalCodes.QueryRealizesIndexFailed, outcome.Refusal?.Code);
    }

    private sealed class FailingSource : IScreenSource
    {
        public string Backend => "failing";

        public ScreenRun Screen(ScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            throw new RealizesIndexException("pangloss batch exited 3 and wrote no analyses.");
    }

    [Fact]
    public void WordsOutWritesOneLinePerWordTypeWithItsTokensOutcomeAndReason()
    {
        var project = GroupCorpusFixture.Create(pristine);
        var screen = Screen(project, new RecordedBuilder()).Value!;
        var path = Path.Combine(_cache, "screen.tsv");
        CorpusScreen.WriteWords(path, screen);

        var bytes = File.ReadAllBytes(path);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal(
            ["word\ttokens\toutcome\treason", "Lisan\t1\tundecided\tunsegmentable", "baha\t1\tno\t", "bahaan\t2\tyes\t", "kaonan\t3\tyes\t", "lisan\t1\tundecided\tcapped"],
            File.ReadAllLines(path));
    }

    [Fact]
    public void TheStoredSummaryTableIsInTheCurrentSchema()
    {
        var project = GroupCorpusFixture.Create(pristine);
        Screen(project, new RecordedBuilder());
        var rows = ProjectStoreCommand.ReadExisting<object>(project, CommandOutcome<object>.Success(new object()), (database, _) =>
            CommandOutcome<object>.Success(new CorpusScreenSummaryRepository(database).List(10))).Value as IReadOnlyList<StoredCorpusScreen>;
        var row = Assert.Single(rows!);
        Assert.Equal("interim: full parse", row.Backend);
        Assert.Equal("parse-input-digest", row.GrammarKind);
    }

    [Fact]
    public void AStoreThatCannotBeWrittenGivesANoteAndStillTheScreen()
    {
        var project = GroupCorpusFixture.Create(pristine);
        Assert.True(Screen(project, new RecordedBuilder()).Succeeded);
        var store = Directory.GetFiles(Path.GetDirectoryName(project)!, "*.motif.db", SearchOption.AllDirectories).Single();
        File.WriteAllText(store, "this is not a database");

        var outcome = Screen(project, new RecordedBuilder());

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains(outcome.Value!.Summary.Notes, note => note.StartsWith("The summary was not stored", StringComparison.Ordinal));
        Assert.Equal(2, outcome.Value.Summary.Types.MayParse);
    }
}
