using System.Security.Cryptography;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>word-decision import</c> and <c>export</c> on a real project.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class WordDecisionCommandTests
{
    private const string Version = "0.1.0";
    private readonly string _project;
    private readonly string _root;
    private readonly string _form;
    private readonly string _msa;
    private readonly string _sense;
    private int _files;

    public WordDecisionCommandTests(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        _project = cache.ProjectId.Path;
        // Beside the project, where an agent may read.
        _root = Path.GetDirectoryName(_project)!;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        _form = CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value;
        _msa = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value;
        _sense = CanonicalId.FromGuid(entry.SensesOS[0].Guid).Value;
        SeededSourceList.AddList(cache, new("LST", "List", "", "word-list", null),
            new("SEC", "Second", "", "word-list", null),
            new("OLD", "Old", "", "word-list", null, "Removed", null));
        new FwDataProjectLoader().SavePrivate(cache);
    }

    private string Right(string word, string by = "agent", string day = "01", string? extra = null) =>
        Row("right-reading", word, by, day, $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]", extra);

    private static string Row(string kind, string word, string by = "agent", string day = "01", params string?[] extra) =>
        "{" + string.Join(",", new[]
        {
            $"\"kind\":\"{kind}\"", $"\"word\":\"{word}\"", $"\"by\":\"{by}\"", $"\"when\":\"2026-12-{day}T10:00:00Z\"",
        }.Concat(extra.Where(item => item is not null))) + "}";

    private string FileOf(params string[] rows)
    {
        var path = Path.Combine(_root, $"rows{_files++}.jsonl");
        File.WriteAllText(path, string.Join("\n", rows) + "\n");
        return path;
    }

    private ImportWordDecisionsResponse Import(string path, string? draft = null, Contract.Requests.Actor? actor = null)
    {
        var outcome = WordDecisionCommands.Import(new(_project, path, "LST", draft), actor ?? TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private void Apply(string path, string draft)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, Version, draft, "Decisions"), TestActors.Person)
            .Succeeded);
        var staged = Import(path, draft);
        Assert.Equal(draft, staged.Draft);
        var rationale = DraftRationale.Write(_project, Version, draft, "The decisions of the file.");
        Assert.True(rationale.Succeeded, rationale.Refusal?.Message);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_project, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(
            new EnqueueDryRunRequest(_project, Version, finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(_root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project, Version, finalized.Value!.ProposalId,
            TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public void AReadingNamedByGuidIsTheReadingItsCanonicalIdsName()
    {
        string Named(string form, string msa) => Row("right-reading", "sita",
            extra: $"\"reading\":[{{\"form\":\"{form}\",\"msa\":\"{msa}\"}}]");
        var form = CanonicalId.Parse(_form).ToGuid().ToString("D");
        var msa = CanonicalId.Parse(_msa).ToGuid().ToString("D");

        var (lines, problem, _) = WordDecisionFile.Read(FileOf(Named(_form, _msa), Named(form, msa),
            Named(form.ToUpperInvariant(), msa.ToUpperInvariant())));

        Assert.Null(problem);
        var readings = lines!.Select(line => line.Decision!.Reading!.Morphs.Single()).ToArray();
        Assert.Equal([readings[0], readings[0], readings[0]], readings);
    }

    [Fact]
    public void TheSameFileASecondTimeWritesNothing()
    {
        var file = FileOf(
            Right("sita", "person", "03"),
            Right("sita", "agent", "02"),
            Right("mutu", "agent", "01"),
            Row("withdrawn", "mutu", "person", "04", $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]"),
            Row("misspelled", "kitu", "person", "01", "\"intended\":\"kiti\""),
            Row("numeral", "tatu"),
            Row("name", "Juma"));
        Apply(file, "decisions");

        var again = Import(file);

        Assert.Equal(0, again.Operations);
        Assert.Equal(0, again.Counts.Written);
        Assert.Equal(0, again.Counts.Held);
        Assert.Equal(1, again.Counts.NotADecision);
    }

    [Fact]
    public void ASentenceAddedLaterIsNotASecondDecisionAndAMovedParagraphStaysWhereItIs()
    {
        Apply(FileOf(Right("sita"), Row("numeral", "tatu")), "first");

        var again = Import(FileOf(Right("sita", extra: "\"sentence\":\"mutu sita.\""), Row("numeral", "tatu")));

        Assert.Equal(0, again.Operations);
        Assert.Equal(2, again.Counts.AlreadyThere);
        Assert.Equal("its sentence, place or reason differs from what was written", Assert.Single(again.Rows).Why);
    }

    [Fact]
    public void AParagraphAPersonRemovedIsNotWrittenAgain()
    {
        var file = FileOf(Row("numeral", "tatu"), Row("non-word", "zzz"));
        Apply(file, "first");
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project)!)
        using (var cache = loader.LoadCacheForWrite(_project, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var text = (IText)cache.ServiceLocator.GetInstance<ICmObjectRepository>()
                    .GetObject(MotifTextComposer.TextIdentity("LST", 1).ToGuid());
                text.ContentsOA.ParagraphsOS.RemoveAt(0);
            });
            loader.Save(cache);
        }

        var again = Import(file);

        Assert.Equal(1, again.Counts.Gone);
        Assert.Equal(1, again.Counts.AlreadyThere);
        Assert.Equal(0, again.Operations);
    }

    [Fact]
    public void RowsThatCannotBeTakenAreListedAndTheOthersGoOn()
    {
        var file = FileOf(
            Row("numeral", "tatu"),
            Row("numeral", "nne", extra: "\"source\":\"TEST\""),
            Row("numeral", "tano", extra: "\"source\":\"OLD\""),
            Row("guess", "sita"),
            Row("right-reading", "saba"),
            Row("numeral", "nane", "person"),
            "{not json");

        var response = Import(file, actor: TestActors.Agent);

        Assert.Equal(1, response.Counts.Written);
        Assert.Equal(1, response.Counts.Held);
        Assert.Equal(5, response.Counts.Refused);
        Assert.Contains("must not be registered as a Source", response.Rows.Single(row => row.Line == 2).Why,
            StringComparison.Ordinal);
        Assert.Contains("must not be registered as a Source", response.Rows.Single(row => row.Line == 3).Why,
            StringComparison.Ordinal);
        Assert.Null(response.Draft);
    }

    [Fact]
    public void AStrictImportWithARefusedRowStagesNothing()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, Version, "strict", "Decisions"), TestActors.Person)
            .Succeeded);

        var outcome = WordDecisionCommands.Import(
            new(_project, FileOf(Row("numeral", "tatu"), Row("guess", "sita")), "LST", "strict", Strict: true),
            TestActors.Person);

        Assert.Equal(RefusalCodes.WordDecisionRowsRefused, outcome.Refusal?.Code);
    }

    [Fact]
    public void AnExportNamesNoRecorderAndOnlyThePersonMarkerIsAPersons()
    {
        using (var database = ProjectMotifDatabase.Open(_project))
        {
            var dispositions = new WordTypeDispositionRepository(database);
            dispositions.Record(["tatu"], DispositionCategory.Numeral, "a number", null, "person", false);
            dispositions.Record(["nne"], DispositionCategory.Numeral, "a number", null, "zebedee", false);
            dispositions.Record(["kitu"], DispositionCategory.Misspelling, "typo", "kiti", "swh-lane", false);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO WordTypeDispositions (FormKey, Form, Category, Evidence, RecordedBy, RecordedUtc) " +
                    "VALUES ('Juma', 'Juma', 'name', 'a man', 'Motif assistant', '2026-01-01T00:00:00Z');";
                command.ExecuteNonQuery();
            }
            dispositions.Record(["tano"], DispositionCategory.Numeral, "a number", null, "zebedee", false);
            dispositions.Clear(["tano"], "zebedee", null);
            dispositions.Record(["sita"], DispositionCategory.Numeral, "a number", null, "assistant", false);
        }
        var path = Path.Combine(_root, "export.jsonl");

        var outcome = WordDecisionCommands.Export(new(_project, path, "store"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.Equal((1, 4, 1), (response.Person, response.Agent, response.NotDecisions));
        Assert.Contains(response.Notices, notice => notice.StartsWith("2 rows were recorded under a name", StringComparison.Ordinal));
        Assert.Contains(response.Notices, notice => notice.StartsWith("1 ended rows", StringComparison.Ordinal));
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("zebedee", text + string.Join(' ', response.Notices), StringComparison.Ordinal);
        Assert.DoesNotContain("swh-lane", text + string.Join(' ', response.Notices), StringComparison.Ordinal);

        Apply(path, "exported");
        var again = Import(path);
        Assert.Equal(0, again.Operations);
        Assert.Equal(4, again.Counts.AlreadyThere);
    }

    private const string InSecond = "\"source\":\"SEC\"";

    private string Wrong(string word, string by = "agent", string day = "01", string? extra = null) =>
        Row("wrong-reading", word, by, day, $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]", extra);

    [Fact]
    public void TheSameDecisionInTwoSourcesIsOneEvaluationAndAParagraphInEach()
    {
        var file = FileOf(Right("sita", extra: "\"source\":\"LST\""), Right("sita", extra: InSecond));
        Assert.Equal(2, Import(file).Counts.Written);

        Apply(file, "two");
        var again = Import(FileOf(Right("sita", extra: InSecond)));

        Assert.Equal(0, again.Operations);
        Assert.Equal(1, again.Counts.AlreadyThere);
    }

    [Theory]
    [InlineData("02", 1)]
    [InlineData("01", 1)]
    public void WhereSourcesDifferTheNewestRowDecidesAndTheOtherIsListed(string secondDay, int olderLine)
    {
        var file = FileOf(Right("sita"), Wrong("sita", day: secondDay, extra: InSecond));

        var response = Import(file);

        Assert.Equal(2, response.Counts.Written);
        Assert.Equal(1, response.Counts.DecidedDifferently);
        var row = Assert.Single(response.Rows);
        Assert.Equal((olderLine, "another Source decided differently"), (row.Line, row.Why));
        Apply(file, "differing");
    }

    [Fact]
    public void AnAgentDoesNotStandAgainstAPersonInAnotherSource()
    {
        // The agent's Source sorts first, so composing Source by Source would write the agent's before the person's.
        var file = FileOf(Wrong("sita", "agent", "02"), Right("sita", "person", extra: InSecond));

        var response = Import(file);

        Assert.Equal((1, 1), (response.Counts.Written, response.Counts.PersonDecided));
        Apply(file, "person-first");
    }

    [Fact]
    public void AnIdGivenToAnotherWordOrDeciderRefusesBothRowsInEitherOrder()
    {
        var agent = Row("numeral", "tatu", extra: "\"id\":\"x\"");
        var person = Row("numeral", "tatu", "person", extra: "\"id\":\"x\"");
        foreach (var file in new[] { FileOf(agent, person), FileOf(person, agent) })
        {
            var response = Import(file);

            Assert.Equal((0, 2), (response.Counts.Written, response.Counts.Refused));
            Assert.Contains("line 2", response.Rows.Single(row => row.Line == 1).Why, StringComparison.Ordinal);
            Assert.Contains("line 1", response.Rows.Single(row => row.Line == 2).Why, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnAppliedIdIsNotTakenByAnotherDeciderWordOrDecision()
    {
        Apply(FileOf(Row("numeral", "tatu", extra: "\"id\":\"x\"")), "first");

        foreach (var reused in new[]
                 {
                     Row("numeral", "tatu", "person", "02", "\"id\":\"x\""),
                     Row("numeral", "nne", extra: "\"id\":\"x\""),
                     Row("non-word", "tatu", extra: "\"id\":\"x\",\"source\":\"SEC\""),
                 })
        {
            var response = Import(FileOf(reused));

            Assert.Equal((0, 1), (response.Operations, response.Counts.Refused));
            var why = Assert.Single(response.Rows).Why;
            Assert.Contains("'x' already belongs to 'tatu'", why, StringComparison.Ordinal);
            Assert.Contains("decided by an agent; give this decision a new id", why, StringComparison.Ordinal);
        }

        var again = Import(FileOf(Row("numeral", "tatu", day: "03", extra: "\"id\":\"x\",\"reason\":\"a count\"")));
        Assert.Equal(1, again.Counts.AlreadyThere);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("current")]
    [InlineData("older")]
    public void AnImportWithoutADraftWritesNothing(string store)
    {
        var file = FileOf(Row("numeral", "tatu"), Right("sita"));
        var located = ProjectStoreCommand.Locate(_project);
        var path = ProjectDatabaseCatalog.DatabasePathFor(located);
        if (store == "current") ProjectMotifDatabase.Open(_project).Dispose();
        else if (store == "older") OlderStoreFixture.Create(path, located);
        var before = Hashes(_root, Path.GetDirectoryName(path)!);

        var outcome = WordDecisionCommands.Import(new(_project, file, "LST"), TestActors.Person);

        if (store == "older") Assert.Equal("store.other-version", outcome.Refusal?.Code);
        else Assert.Equal(2, outcome.Value?.Counts.Written);
        Assert.Equal(before, Hashes(_root, Path.GetDirectoryName(path)!));
    }

    // Every entry and each file's content; SQLite's own index files come and go with any read.
    private static string[] Hashes(params string[] folders) => folders.Distinct()
        .SelectMany(folder => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        .Where(entry => !entry.EndsWith("-shm", StringComparison.Ordinal) && !entry.EndsWith("-wal", StringComparison.Ordinal))
        .Select(entry => Directory.Exists(entry)
            ? entry
            : $"{entry} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry)))}")
        .Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void AHeldRowsParagraphIsFoundInTheTextsOfItsSourceAlone()
    {
        var words = Enumerable.Range(0, 40).Select(number => $"neno{(char)('a' + number / 5)}{(char)('a' + number % 5)}")
            .ToArray();
        Apply(FileOf(words.Select(word => Row("numeral", word)).ToArray()), "many");
        var file = FileOf(words.Select(word => Row("numeral", word, extra: "\"reason\":\"a count\"")).ToArray());
        AppliedParagraphs? applied = null;

        var outcome = WordDecisionCommands.Import(new(_project, file, "LST"), TestActors.Person, seen => applied = seen);

        Assert.Equal(words.Length, outcome.Value?.Counts.AlreadyThere);
        // One lookup to see whose the id is and one for the held row, however many paragraphs there are.
        Assert.InRange(applied!.Looked, words.Length, words.Length * 3);
    }

    [Fact]
    public void TheWordDecisionExemptionHoldsOnlyWhatAnImportStaged()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, Version, "exempt", "Decisions"), TestActors.Person)
            .Succeeded);
        Import(FileOf(Right("sita"), Row("misspelled", "kitu", "person", extra: "\"intended\":\"kiti\"")), "exempt");
        SetBlackRecordRequest request = new(_project, Version, "exempt", NotApplicable: "word-decision",
            Reason: "Records what was decided");

        var recorded = ProposalCommands.SetBlackRecord(request, TestActors.Person);
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);

        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project, Version, "exempt", _sense, "en", "other"),
            TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.Equal(RefusalCodes.ProposalBlackExemptionViolated,
            ProposalCommands.SetBlackRecord(request, TestActors.Person).Refusal?.Code);
    }

    [Fact]
    public void AReportNeverReplacesAFileAndNothingIsStaged()
    {
        var file = FileOf(Row("numeral", "tatu"));
        var before = File.ReadAllText(file);

        var outcome = WordDecisionCommands.Import(new(_project, file, "LST", ReportPath: file), TestActors.Person);

        Assert.Equal(RefusalCodes.WordDecisionReportUnwritable, outcome.Refusal?.Code);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    public void AChangedTagIsSaidEvenWhenTheReasonChangedToo()
    {
        Apply(FileOf(Row("numeral", "tatu")), "first");
        ChangeFirstText(text => text.ContentsOA.TagsOC.Clear());

        var again = Import(FileOf(Row("numeral", "tatu", extra: "\"reason\":\"a count\"")));

        Assert.Equal(1, again.Counts.Held);
        Assert.EndsWith("its tag differs", Assert.Single(again.Rows).Why, StringComparison.Ordinal);
    }

    [Fact]
    public void ADecisionParagraphNoStoredProposalWroteIsWarnedOf()
    {
        var file = FileOf(Row("numeral", "tatu"));
        Apply(file, "first");
        Assert.DoesNotContain(Import(file).Notices, notice => notice.Contains("by hand", StringComparison.Ordinal));
        ChangeFirstText(text => text.ContentsOA.ParagraphsOS.Add(text.Cache.ServiceLocator
            .GetInstance<IStTxtParaFactory>().Create()));

        var again = Import(file);

        Assert.Contains(again.Notices, notice => notice.StartsWith("1 decision paragraphs", StringComparison.Ordinal));
    }

    [Fact]
    public void ANoticeNamesTwentyWordsAndCountsTheRest()
    {
        var reading = $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]";
        var rows = Enumerable.Range(0, 25)
            .Select(number => $"neno{(char)('a' + number / 5)}{(char)('a' + number % 5)}")
            .SelectMany(word => new[] { Row("withdrawn", word, "person", "02", reading), Right(word) }).ToArray();

        var response = Import(FileOf(rows));

        var notice = Assert.Single(response.Notices,
            item => item.StartsWith("Not written, a newer decision stands", StringComparison.Ordinal));
        Assert.Contains("and 5 more words", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExportWithoutAStoreOrFromElsewhereHasItsOwnRefusal()
    {
        var path = Path.Combine(_root, "none.jsonl");

        Assert.Equal(RefusalCodes.WordDecisionNoStore,
            WordDecisionCommands.Export(new(_project, path, "store"), TestActors.Person).Refusal?.Code);
        Assert.Equal(RefusalCodes.WordDecisionSourceUnknown,
            WordDecisionCommands.Export(new(_project, path, "ledger"), TestActors.Person).Refusal?.Code);
    }

    [Fact]
    public void ADecisionInATextThatLostItsGenreStillStands()
    {
        var reading = $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]";
        Apply(FileOf(Row("withdrawn", "mutu", "person", "05", reading)), "first");
        ChangeFirstText(text => text.GenresRC.Clear());

        var older = Import(FileOf(Right("mutu", "agent", "02", "\"source\":\"SEC\"")));

        Assert.Equal(1, older.Counts.NewerStands);
        Assert.Equal(0, older.Operations);
    }

    [Fact]
    public void AnImportThatWouldWriteIntoATextThatLostItsGenreIsRefusedBeforeComposing()
    {
        Apply(FileOf(Row("numeral", "tatu")), "first");
        ChangeFirstText(text => text.GenresRC.Clear());

        var same = Import(FileOf(Row("numeral", "tatu")));
        var more = WordDecisionCommands.Import(
            new(_project, FileOf(Row("numeral", "tatu"), Row("numeral", "nne")), "LST", null), TestActors.Person);

        Assert.Equal(1, same.Counts.AlreadyThere);
        Assert.Equal(RefusalCodes.TextMotifGenreMissing, more.Refusal?.Code);
        Assert.Contains(LangProjectTextsGenreOperationKinds.Restore, more.Refusal!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"source\":\"SEC\",\"picked\":true", 0)]
    [InlineData(null, 0)]
    [InlineData("\"source\":\"SEC\"", 1)]
    public void OnlyARowNamingItsOwnSourceWithoutAPickedPlaceMakesASecondParagraph(string? extra, int written)
    {
        const string place = "\"sentence\":\"mutu tatu sita.\",\"place\":\"a.txt:1\",\"picked\":true";
        Apply(FileOf(Row("numeral", "tatu", extra: "\"source\":\"LST\"," + place)), "first");

        var outcome = WordDecisionCommands.Import(
            new(_project, FileOf(Row("numeral", "tatu", extra: extra)), "SEC", null), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(written, outcome.Value!.Counts.Written);
        Assert.Equal(1 - written, outcome.Value!.Counts.AlreadyThere);
    }

    [Fact]
    public void APickedDecisionAPersonRemovedStaysRemovedUnderAnotherSource()
    {
        const string place = "\"sentence\":\"mutu tatu sita.\",\"place\":\"a.txt:1\",\"picked\":true";
        Apply(FileOf(Row("numeral", "tatu", extra: "\"source\":\"LST\"," + place)), "first");
        ChangeFirstText(text => text.ContentsOA.ParagraphsOS.RemoveAt(0));

        var moved = Import(FileOf(Row("numeral", "tatu", extra: "\"source\":\"SEC\"," + place)));

        Assert.Equal(1, moved.Counts.Gone);
        Assert.Equal(0, moved.Operations);
    }

    [Fact]
    public void ARowIsNotAlreadyThereForARefusedRowThatRecordsTheSameDecision()
    {
        var response = Import(FileOf(
            Row("numeral", "tatu", extra: "\"id\":\"a\",\"sentence\":\"mutu sita.\""),
            Row("numeral", "tatu", extra: "\"id\":\"b\"")));

        Assert.Equal(1, response.Counts.Refused);
        Assert.Equal(1, response.Counts.Written);
        Assert.Equal(0, response.Counts.AlreadyThere);
    }

    [Fact]
    public void ARowANewerDecisionOutdatesIsNotAlreadyThereForItsTwin()
    {
        var reading = $"\"reading\":[{{\"form\":\"{_form}\",\"msa\":\"{_msa}\"}}]";
        Apply(FileOf(Row("withdrawn", "mutu", "person", "05", reading)), "first");

        var older = Import(FileOf(Right("mutu", "agent", "02", "\"id\":\"a\""),
            Right("mutu", "agent", "02", "\"id\":\"b\"")));

        Assert.Equal(2, older.Counts.NewerStands);
        Assert.Equal(0, older.Counts.AlreadyThere);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARowNamingItsSourceRecordsTheDecisionForTheSameRowWithoutOne(bool sourcedFirst)
    {
        string[] rows = [Row("numeral", "tatu"), Row("numeral", "tatu", extra: "\"source\":\"SEC\"")];

        var response = Import(FileOf(sourcedFirst ? [rows[1], rows[0]] : rows));

        Assert.Equal(1, response.Counts.Written);
        Assert.Equal(1, response.Counts.AlreadyThere);
    }

    [Fact]
    public void ARefusedRowIsNotCountedAsWrittenWithoutItsSentence()
    {
        var response = Import(FileOf(Row("numeral", "ta,tu",
            extra: "\"sentence\":\"ta,tu mutu.\",\"place\":\"a.txt:1\",\"picked\":true")));

        Assert.Equal(1, response.Counts.Refused);
        Assert.DoesNotContain(response.Notices, notice => notice.StartsWith("Written without", StringComparison.Ordinal));
    }

    [Fact]
    public void NothingIsStagedWhenALaterSourcesTextLeftTheGenre()
    {
        Apply(FileOf(Row("numeral", "tatu"), Row("numeral", "nne", extra: "\"source\":\"SEC\"")), "first");
        ChangeFirstText(text => text.GenresRC.Clear(), "SEC");
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, Version, "more", "Decisions"), TestActors.Person)
            .Succeeded);

        var outcome = WordDecisionCommands.Import(new(_project,
            FileOf(Row("numeral", "tano"), Row("numeral", "mbili", extra: "\"source\":\"SEC\"")), "LST", "more"),
            TestActors.Person);

        Assert.Equal(RefusalCodes.TextMotifGenreMissing, outcome.Refusal?.Code);
        var draft = ProposalCommands.Show(new ShowProposalRequest(_project, Version, "more"), TestActors.Person);
        Assert.True(draft.Succeeded, draft.Refusal?.Message);
        Assert.Empty(draft.Value!.Operations);
    }

    [Fact]
    public void TheDispositionsAreReadBackFromTheProjectAlone()
    {
        Apply(FileOf(
            Row("misspelled", "kitu", "person", "01", "\"intended\":\"kiti\"", "\"reason\":\"slip\""),
            Row("numeral", "tatu"),
            Row("foreign-word", "okay", "person", "01"),
            Row("abbreviation", "okay", "agent", "05"),
            Row("non-word", "zzz", "agent", "01"),
            Row("withdrawn", "zzz", "person", "02"),
            Right("sita", "person")), "decisions");

        var read = Dispositions();

        Assert.Equal(["kitu", "okay", "tatu"], read.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("misspelling", "kiti", "slip", false, "2026-12-01T10:00:00Z"),
            (read["kitu"].Category, read["kitu"].Intended, read["kitu"].Evidence, read["kitu"].ByAgent, read["kitu"].When));
        Assert.Equal(("numeral", true), (read["tatu"].Category, read["tatu"].ByAgent));
        // A person's decision stands over an agent's later one.
        Assert.Equal(("other-language", false), (read["okay"].Category, read["okay"].ByAgent));

        var withHistory = DispositionsWithHistory();
        var okayHistory = Assert.Single(withHistory.History["okay"]);
        Assert.Equal(("abbreviation", "replaced", "person"),
            (okayHistory.Disposition.Category, okayHistory.EndedKind, okayHistory.EndedBy));
        var zzzHistory = Assert.Single(withHistory.History["zzz"]);
        Assert.Equal(("non-word", "cleared", "person"),
            (zzzHistory.Disposition.Category, zzzHistory.EndedKind, zzzHistory.EndedBy));
    }

    [Fact]
    public void ASpellingAPersonMarksCorrectAgainIsNoLongerAMisspelling()
    {
        Apply(FileOf(Row("misspelled", "kitu", "person", "01")), "decisions");
        Assert.Equal("misspelling", Dispositions()["kitu"].Category);
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project)!)
        using (var cache = loader.LoadCacheForWrite(_project, lease))
        {
            var form = TsStringUtils.MakeString("kitu", cache.DefaultVernWs);
            Assert.True(cache.ServiceLocator.GetInstance<IWfiWordformRepository>().TryGetObject(form, out var wordform));
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.SpellingStatus = 1);
            loader.Save(cache);
        }

        var withHistory = DispositionsWithHistory();
        Assert.DoesNotContain("kitu", withHistory.Standing.Keys);
        var ended = Assert.Single(withHistory.History["kitu"]);
        Assert.Equal(("misspelling", "cleared", "person", "Marked correct in FieldWorks."),
            (ended.Disposition.Category, ended.EndedKind, ended.EndedBy, ended.EndedNote));
    }

    [Fact]
    public void APersonsIncorrectSpellingMarkInFieldWorksOutranksAnAgentsNote()
    {
        Apply(FileOf(Row("non-word", "kitu", "agent", "01"), Row("foreign-word", "okay", "person", "01")), "decisions");
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project)!)
        using (var cache = loader.LoadCacheForWrite(_project, lease))
        {
            var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
            var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
            var kitu = TsStringUtils.MakeString("kitu", cache.DefaultVernWs);
            var okay = TsStringUtils.MakeString("okay", cache.DefaultVernWs);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                if (!wordforms.TryGetObject(kitu, out var kituForm))
                {
                    kituForm = factory.Create();
                    kituForm.Form.set_String(cache.DefaultVernWs, kitu);
                }
                kituForm.SpellingStatus = (int)SpellingStatusStates.incorrect;
                if (!wordforms.TryGetObject(okay, out var okayForm))
                {
                    okayForm = factory.Create();
                    okayForm.Form.set_String(cache.DefaultVernWs, okay);
                }
                okayForm.SpellingStatus = (int)SpellingStatusStates.incorrect;
            });
            loader.Save(cache);
        }

        var withHistory = DispositionsWithHistory();
        Assert.Equal(("misspelling", false), (withHistory.Standing["kitu"].Category, withHistory.Standing["kitu"].ByAgent));
        var replaced = Assert.Single(withHistory.History["kitu"]);
        Assert.Equal(("non-word", "replaced", "person", "Marked incorrect in FieldWorks."),
            (replaced.Disposition.Category, replaced.EndedKind, replaced.EndedBy, replaced.EndedNote));
        // A person's own Note still stands over a bare FieldWorks spelling status.
        Assert.Equal(("other-language", false), (withHistory.Standing["okay"].Category, withHistory.Standing["okay"].ByAgent));
    }

    private IReadOnlyDictionary<string, ProjectDisposition> Dispositions()
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_project)!;
        using var cache = loader.LoadCacheForWrite(_project, lease);
        return ProjectDispositions.Read(cache);
    }

    private ProjectDispositionSet DispositionsWithHistory()
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_project)!;
        using var cache = loader.LoadCacheForWrite(_project, lease);
        return ProjectDispositions.ReadWithHistory(cache);
    }

    private void ChangeFirstText(Action<IText> change, string source = "LST")
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_project)!;
        using var cache = loader.LoadCacheForWrite(_project, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => change((IText)cache.ServiceLocator
            .GetInstance<ICmObjectRepository>().GetObject(MotifTextComposer.TextIdentity(source, 1).ToGuid())));
        loader.Save(cache);
    }
}
