using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Corpus.Ledger;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>Word-type coverage over lane ledger files: the Done tests, the state table, what is Open and every refusal.</summary>
public sealed class CoverageCommandsTests : IDisposable
{
    private const string Revision = "rev-a";
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly string _root = MachineScope.Scratch("motif-coverage", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    private readonly IDisposable _openProjector;

    public CoverageCommandsTests()
    {
        // The project is a placeholder file, so the Readings reader names alpha's Reading instead.
        _openProjector = CoverageParse.OpenProjector.Set(_ => new FakeProjector(() => ReadingProjection.SenseFree(Reading(1, 2))));
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "lane.fwdata");
        File.WriteAllText(_project, "placeholder");
    }

    public void Dispose()
    {
        _openProjector.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static string Id(int n) => CanonicalId.FromGuid(new Guid(n, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1)).Value;
    private static string Reading(int entry, int morph) => $"{Id(entry)}/{Id(entry + 100)}/{Id(entry + 200)}|{Id(morph)}|";

    private static string Row(string word, long tokens, string state, string expected = "", string cls = "", string evidence = "",
        string revision = Revision) => string.Join('\t', word, tokens.ToString(), state, expected, cls, evidence, "p", revision);

    private static string LedgerText(params string[] rows) =>
        LedgerTsvReader.Header + "\n" + string.Concat(rows.Select(row => row + "\n"));

    private static string Sidecar(long rowCount, long tokenSum) => $$"""
        {"tokenizerId":"t@1","tokenizerSha256":"{{Pin}}","fold":"none","normalization":"NFC","sourceIds":["s1"],
         "scopeFilter":"all","frequencySource":"freq.tsv","grammarRevision":"{{Revision}}","rowCount":{{rowCount}},"tokenSum":{{tokenSum}}}
        """;

    private static TypeCheck Complete(bool present, params string[] produced) =>
        new(CheckCompleteness.Complete, present, false, produced);

    private static string Frequency(params (string Word, long Weight)[] entries) =>
        string.Concat(entries.Select(item => $"{item.Word}\t{item.Weight}\n"));

    private CoverageRequest Write(string[] rows, (string Word, long Weight)[] frequency, int? limit = 50, bool tokens = false)
    {
        var ledger = LedgerText(rows);
        var parsed = LedgerTsvReader.Read(Encoding.UTF8.GetBytes(ledger));
        return Write(ledger, Sidecar(parsed.Rows.Count, parsed.TokenSum),
            Frequency(frequency), limit, tokens);
    }

    private CoverageRequest Write(string ledger, string sidecar, string frequency, int? limit = 50, bool tokens = false)
    {
        var ledgerPath = Path.Combine(_root, "ledger.tsv");
        var sidecarPath = Path.Combine(_root, "ledger.meta.json");
        var frequencyPath = Path.Combine(_root, "freq.tsv");
        File.WriteAllText(ledgerPath, ledger);
        File.WriteAllText(sidecarPath, sidecar);
        File.WriteAllText(frequencyPath, frequency);
        return new(_project, "1.0", ledgerPath, sidecarPath, frequencyPath, Limit: limit, Tokens: tokens);
    }

    private static CommandOutcome<MeasureInputs> NoStore(MeasureNeeds _) => Checks()(_);

    private static Func<MeasureNeeds, CommandOutcome<MeasureInputs>> Checks(params (string Word, TypeCheck Check)[] checks) =>
        _ => CommandOutcome<MeasureInputs>.Success(new(
            new LiveParse(checks.ToDictionary(item => item.Word, item => item.Check), Revision, false, 0, checks.Length, 0, 0), null));

    private static CoverageResponse Succeeded(CommandOutcome<CoverageResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static string[] TwoTypes() => [Row("alpha", 3, "Expected", Reading(1, 2)), Row("beta", 2, "Open", cls: "compounding")];

    [Fact]
    public void ARankedListOverTheReadBudgetIsRefusedWithoutOutAndWrittenWholeToAFileWithIt()
    {
        var words = Enumerable.Range(0, 200).Select(i => $"word{i:000}").ToArray();
        var request = Write(words.Select(word => Row(word, 5, "Open", cls: "compounding")).ToArray(), words.Select(word => (word, 5L)).ToArray(), limit: 200);

        var refused = CoverageCommands.Measure(request, TestActors.Person, NoStore);
        Assert.Equal("coverage.over-budget", refused.Refusal!.Code);
        Assert.Equal("200", refused.Refusal.Facts!["rows"]);
        Assert.Equal("8192", refused.Refusal.Facts["budgetBytes"]);
        Assert.Contains("--out", refused.Refusal.Message, StringComparison.Ordinal);

        var file = Path.Combine(_root, "coverage.json");
        var written = Succeeded(CoverageCommands.Measure(request with { Out = file }, TestActors.Person, NoStore));
        Assert.Empty(written.Open.Ranked);
        Assert.Equal((file, 200), (written.Out!.Path, written.Out.Rows));
        Assert.Contains("word199", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.False(CoverageCommands.Measure(request with { Out = file }, TestActors.Person, NoStore).Succeeded);
        Assert.Equal(200, Succeeded(CoverageCommands.Measure(request with { Out = file, Force = true }, TestActors.Person, NoStore)).Out!.Rows);
    }

    [Fact]
    public void ADefaultCoverageOnAnOrdinaryGrammarFitsTheReadBudgetAndSaysWhatItLeftOut()
    {
        var words = Enumerable.Range(0, 120).Select(i => $"nkurunziza-word{i:000}").ToArray();
        var rows = words.Select((word, i) => Row(word, 5, "Open", cls: $"Inflection.Class.Mechanism.{i % 30:00}")).ToArray();
        var request = Write(rows, words.Select(word => (word, 5L)).ToArray(), limit: null);

        var report = Succeeded(CoverageCommands.Measure(request, TestActors.Person, NoStore));

        Assert.True(ReadBudget.EmittedBytes(report) <= ReadBudget.Bytes);
        Assert.Equal(CoverageCommands.MechanismCap, report.Open.ByMechanism.Count);
        Assert.Equal(120 - report.Open.Ranked.Count, report.Open.RankedOmitted);
        Assert.StartsWith(report.Open.RankedOmitted + " recurring", report.Open.NextStep, StringComparison.Ordinal);
        Assert.Contains("--out", report.Open.NextStep, StringComparison.Ordinal);
        Assert.DoesNotContain("--limit", report.Open.NextStep, StringComparison.Ordinal);
    }

    [Fact]
    public void ADefaultCoverageWithLongNonAsciiNamesAndManyMechanismsStillFitsTheReadBudget()
    {
        // Each Tamil letter is escaped to six bytes, and every mechanism name is long and distinct.
        string Word(int i) => string.Concat(Enumerable.Repeat("\u0BA4\u0BAE\u0BBF\u0BB4", 10)) + i.ToString("000");
        var words = Enumerable.Range(0, 150).Select(Word).ToArray();
        var rows = words.Select((word, i) => Row(word, 5, "Open", cls: new string('m', 70) + $"-{i:000}")).ToArray();
        var request = Write(rows, words.Select(word => (word, 5L)).ToArray(), limit: null, tokens: true);

        var report = Succeeded(CoverageCommands.Measure(request, TestActors.Person, NoStore));

        Assert.True(ReadBudget.EmittedBytes(report) <= ReadBudget.Bytes);
        Assert.True(report.Open.Ranked.Count >= 1);
        Assert.Equal(150, report.Open.RankedTotal);
        Assert.Equal(150 - report.Open.Ranked.Count, report.Open.RankedOmitted);
        Assert.NotNull(report.Open.NextStep);
    }

    [Fact]
    public void ADefaultCoverageWhoseFixedPartAloneIsOverTheBudgetIsRefusedNamingOut()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)], limit: null);
        var hugeRevision = new string('r', 9000);
        var live = new LiveParse(new Dictionary<string, TypeCheck>(), hugeRevision, false, 0, 0, 0, 0);

        var outcome = CoverageCommands.Measure(request, TestActors.Person, _ => CommandOutcome<MeasureInputs>.Success(new(live, null)));

        Assert.Equal(RefusalCodes.CoverageOverBudget, outcome.Refusal!.Code);
        Assert.Contains("--out", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExplicitLimitThatDoesNotFitIsStillRefusedAndOutWritesTheWholeAnswer()
    {
        var words = Enumerable.Range(0, 200).Select(i => $"nkurunziza-word{i:000}").ToArray();
        var rows = words.Select((word, i) => Row(word, 5, "Open", cls: $"Inflection.Class.Mechanism.{i % 30:00}")).ToArray();
        var request = Write(rows, words.Select(word => (word, 5L)).ToArray(), limit: 200);

        Assert.Equal(RefusalCodes.CoverageOverBudget, CoverageCommands.Measure(request, TestActors.Person, NoStore).Refusal!.Code);
        var file = Path.Combine(_root, "all.json");
        var whole = Succeeded(CoverageCommands.Measure(request with { Limit = null, Out = file }, TestActors.Person, NoStore));
        Assert.Equal(200, whole.Out!.Rows);
    }

    [Fact]
    public void ATypeTheParseHasNoWordForKeepsTheLedgersStateStaleAndIsCounted()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);

        var report = Succeeded(CoverageCommands.Measure(request, TestActors.Person, NoStore));

        Assert.Equal(1, report.SchemaVersion);
        Assert.Equal(2, report.Measured.TypesNotParsed);
        Assert.Equal("unmeasured", report.Done.Verdict);
        Assert.Equal("unmeasured", report.Done.Accounted.Verdict);
        Assert.Contains("recurring-open-unproved", report.Done.Accounted.Reasons);
        Assert.Equal(["audit-sample-absent"], report.Done.Correct.Reasons);
        Assert.Equal(["protected-set-absent"], report.Done.Stable.Reasons);
        Assert.Equal(new CoverageMechanismCount(1, 0, 1), report.Open.ByMechanism["compounding"]);
        Assert.Equal(new CoverageTally(1, 2), report.Open.Recurring);
        Assert.Equal(Revision, report.Stamp.LedgerRevision);
        Assert.Equal("t@1", report.Stamp.TokenizerId);
        Assert.Equal(64, report.Stamp.LedgerSha256.Length);
        Assert.Equal(64, report.Stamp.FrequencySha256.Length);
    }

    [Fact]
    public void ACurrentCheckThatProvesARecurringTypeOpenFailsAccounted()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);

        var report = Succeeded(CoverageCommands.Measure(request,
            TestActors.Person, Checks(("alpha", Complete(true, Reading(1, 2))), ("beta", Complete(false)))));

        Assert.Equal("fail", report.Done.Verdict);
        Assert.Equal("fail", report.Done.Accounted.Verdict);
        Assert.Equal(["recurring-open-current"], report.Done.Accounted.Reasons);
        Assert.Equal(1, report.Done.Accounted.Counts["recurringOpenTypes"]);
        Assert.Equal(new CoverageMechanismCount(1, 1, 0), report.Open.ByMechanism["compounding"]);
        Assert.Equal(new CoverageTally(1, 3), report.ByState.Expected.Current);
        var ranked = Assert.Single(report.Open.Ranked);
        Assert.Equal(new CoverageRankedOpen("beta", 2, "compounding", false), ranked);
    }

    [Fact]
    public void EveryRecurringTypeAccountedPassesTheAccountedTestWhileTheOthersStayUnmeasured()
    {
        var request = Write([Row("alpha", 3, "Expected", Reading(1, 2)), Row("beta", 2, "Disposition", cls: "other-language", evidence: "a quote")],
            [("alpha", 3), ("beta", 2)]);

        var report = Succeeded(CoverageCommands.Measure(request,
            TestActors.Person, Checks(("alpha", Complete(true, Reading(1, 2))), ("beta", Complete(false)))));

        Assert.Equal("pass", report.Done.Accounted.Verdict);
        Assert.Empty(report.Done.Accounted.Reasons);
        Assert.Equal("unmeasured", report.Done.Verdict);
        Assert.Equal(new CoverageTally(1, 2), report.ByState.Disposition.Current);
        Assert.Empty(report.Open.ByMechanism);
        Assert.Empty(report.Open.Ranked);
    }

    [Fact]
    public void LimitCapsTheRankedListHeaviestFirstAndKeepsTheTotal()
    {
        var request = Write([Row("a", 5, "Open"), Row("b", 4, "Open", cls: "clitic"), Row("c", 3, "Open")],
            [("a", 5), ("b", 4), ("c", 3)], limit: 2);

        var report = Succeeded(CoverageCommands.Measure(request,
            TestActors.Person, Checks(("a", Complete(false)), ("b", Complete(false)), ("c", Complete(false)))));

        Assert.Equal(["a", "b"], report.Open.Ranked.Select(item => item.Word));
        Assert.Equal(3, report.Open.RankedTotal);
        Assert.Equal(new CoverageMechanismCount(2, 2, 0), report.Open.ByMechanism["unclassified"]);
        Assert.Equal(new CoverageMechanismCount(1, 1, 0), report.Open.ByMechanism["clitic"]);
    }

    [Fact]
    public void TheTokenShareAppearsOnlyWhenAsked()
    {
        var rows = new[] { Row("a", 3, "Expected", Reading(1, 2)), Row("s", 1, "Open") };
        var frequency = new[] { ("a", 3L), ("s", 1L) };
        var checks = Checks(("a", Complete(true, Reading(1, 2))), ("s", Complete(false)));

        var without = Succeeded(CoverageCommands.Measure(Write(rows, frequency), TestActors.Person, checks));
        var with = Succeeded(CoverageCommands.Measure(Write(rows, frequency, tokens: true), TestActors.Person, checks));

        Assert.Null(without.TokenShare);
        Assert.Equal(0.25, with.TokenShare);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public void ALimitOutsideOneToTwoHundredIsRefused(int limit)
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)], limit);

        var refusal = CoverageCommands.Measure(request, TestActors.Person, NoStore).Refusal;

        Assert.Equal(RefusalCodes.CoverageInvalidRequest, refusal?.Code);
    }

    [Fact]
    public void AFrequencyFormatOutsideTheListIsRefusedAndJsonAndHeaderFormatsRead()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);

        Assert.Equal(RefusalCodes.CoverageInvalidRequest,
            CoverageCommands.Measure(request with { FrequencyFormat = "csv" }, TestActors.Person, NoStore).Refusal?.Code);

        File.WriteAllText(request.FrequencyPath, "word\tcount\n" + Frequency(("alpha", 3), ("beta", 2)));
        Assert.True(CoverageCommands.Measure(request with { FrequencyFormat = "tsv-header" }, TestActors.Person, NoStore).Succeeded);

        var jsonPath = Path.Combine(_root, "freq.json");
        File.WriteAllText(jsonPath, "{\"alpha\":3,\"beta\":2}");
        Assert.True(CoverageCommands.Measure(request with { FrequencyPath = jsonPath }, TestActors.Person, NoStore).Succeeded);
    }

    [Fact]
    public void AMissingFileIsRefusedByNameAndAMissingSidecarHasItsOwnCode()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);

        Assert.Equal(RefusalCodes.CoverageFileUnreadable,
            CoverageCommands.Measure(request with { LedgerPath = Path.Combine(_root, "none.tsv") }, TestActors.Person, NoStore).Refusal?.Code);
        Assert.Equal(RefusalCodes.CoverageSidecarMissing,
            CoverageCommands.Measure(request with { SidecarPath = Path.Combine(_root, "none.json") }, TestActors.Person, NoStore).Refusal?.Code);
        Assert.Equal(RefusalCodes.CoverageFileUnreadable,
            CoverageCommands.Measure(request with { FrequencyPath = Path.Combine(_root, "none.tsv") }, TestActors.Person, NoStore).Refusal?.Code);
        Assert.Equal(RefusalCodes.CoverageInvalidRequest,
            CoverageCommands.Measure(request with { LedgerPath = " " }, TestActors.Person, NoStore).Refusal?.Code);
    }

    public static TheoryData<string> AllRefusalCodes()
    {
        var data = new TheoryData<string>();
        foreach (var code in Enum.GetNames<LedgerRefusalCode>()) data.Add(code);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllRefusalCodes))]
    public void EveryLedgerRefusalCodeSurfacesOnceAsARegisteredCoverageCode(string codeName)
    {
        var code = Enum.Parse<LedgerRefusalCode>(codeName);
        var good = Row("a", 1, "Unverified");
        var request = Write([good], [("a", 1)]);
        var checks = Checks(("a", Complete(false)));
        string Ledger(string body) => LedgerTsvReader.Header + "\n" + body + "\n";
        var good1 = Sidecar(1, 1);
        (CoverageRequest Request, Func<MeasureNeeds, CommandOutcome<MeasureInputs>> Store) Case() => code switch
        {
            LedgerRefusalCode.NotUtf8 => Bytes(request, ledger: [0xFF, 0xFE, 0x41]),
            LedgerRefusalCode.EmptyFile => Bytes(request, ledger: []),
            LedgerRefusalCode.BadHeader => (Write(LedgerTsvReader.Header.Replace("tokens", "count") + "\n" + good + "\n", good1, "a\t1\n"), checks),
            LedgerRefusalCode.WrongFieldCount => (Write(Ledger(good + "\textra"), good1, "a\t1\n"), checks),
            LedgerRefusalCode.EmptyWord => (Write(Ledger(Row("", 1, "Unverified")), good1, "a\t1\n"), checks),
            LedgerRefusalCode.EmptyGrammarRevision => (Write(Ledger(Row("a", 1, "Unverified", revision: "")), good1, "a\t1\n"), checks),
            LedgerRefusalCode.BadTokens => (Write(Ledger(Row("a", 0, "Unverified")), good1, "a\t1\n"), checks),
            LedgerRefusalCode.BadState => (Write(Ledger(Row("a", 1, "Accepted")), good1, "a\t1\n"), checks),
            LedgerRefusalCode.BadExpectedReadings => (Write(Ledger(Row("a", 1, "Expected", Reading(1, 2) + "|x")), good1, "a\t1\n"), checks),
            LedgerRefusalCode.RowCountMismatch => (Write(Ledger(good), Sidecar(2, 1), "a\t1\n"), checks),
            LedgerRefusalCode.TokenSumMismatch => (Write(Ledger(good), Sidecar(1, 9), "a\t1\n"), checks),
            LedgerRefusalCode.DigestMismatch => (Write(Ledger(good),
                good1.Replace("\"rowCount\"", "\"ledgerSha256\":\"" + new string('0', 64) + "\",\"rowCount\""), "a\t1\n"), checks),
            LedgerRefusalCode.SidecarMissing => (request with { SidecarPath = Path.Combine(_root, "absent.json") }, checks),
            LedgerRefusalCode.SidecarInvalidJson => (Write(Ledger(good), "not json", "a\t1\n"), checks),
            LedgerRefusalCode.SidecarDuplicateKey => (Write(Ledger(good), "{\"a\":1,\"a\":2}", "a\t1\n"), checks),
            LedgerRefusalCode.SidecarMissingKey => (Write(Ledger(good), good1.Replace("\"scopeFilter\":\"all\",", ""), "a\t1\n"), checks),
            LedgerRefusalCode.SidecarInvalidValue => (Write(Ledger(good), good1.Replace("NFC", "NFKC"), "a\t1\n"), checks),
            LedgerRefusalCode.FrequencyMalformed => (Write(Ledger(good), good1, "a\tmany\n"), checks),
            _ => throw new ArgumentOutOfRangeException(nameof(code)),
        };
        var (run, store) = Case();

        var refusal = CoverageCommands.Measure(run, TestActors.Person, store).Refusal;

        Assert.NotNull(refusal);
        Assert.StartsWith("coverage.", refusal.Code, StringComparison.Ordinal);
        Assert.Equal(CoverageCommands.CodeFor(code), refusal.Code);
        Assert.True(RefusalCatalog.Specs.ContainsKey(refusal.Code), refusal.Code);
    }

    [Fact]
    public void EveryLedgerRefusalCodeMapsToADistinctRegisteredCode()
    {
        var codes = Enum.GetValues<LedgerRefusalCode>().Select(CoverageCommands.CodeFor).ToArray();

        Assert.Equal(codes.Length, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.True(RefusalCatalog.Specs.ContainsKey(code), code));
    }

    [Fact]
    public void ARowRefusalNamesItsLineNumber()
    {
        var request = Write(LedgerText(Row("a", 1, "Unverified"), Row("b", 0, "Unverified")), Sidecar(2, 1), "a\t1\n");

        var refusal = CoverageCommands.Measure(request, TestActors.Person, NoStore).Refusal;

        Assert.Equal(RefusalCodes.CoverageBadTokens, refusal?.Code);
        Assert.Equal("3", refusal?.Facts?["row"]);
    }

    private (CoverageRequest, Func<MeasureNeeds, CommandOutcome<MeasureInputs>>) Bytes(CoverageRequest request, byte[] ledger)
    {
        File.WriteAllBytes(request.LedgerPath, ledger);
        return (request, NoStore);
    }
    [Fact]
    public void ARefusalNamesTheFileAtFaultAndAsksForTheNextStep()
    {
        var good = Row("a", 1, "Unverified");
        var ledger = LedgerText(good);
        var badHeader = LedgerTsvReader.Header.Replace("tokens", "count") + "\n" + good + "\n";

        void Check(CoverageRequest run, string file, string hint)
        {
            var message = CoverageCommands.Measure(run, TestActors.Person, NoStore).Refusal!.Message;
            Assert.True(message.Contains(file, StringComparison.Ordinal), message);
            Assert.True(message.Contains("Next:", StringComparison.Ordinal), message);
            Assert.True(message.Contains(hint, StringComparison.OrdinalIgnoreCase), message);
        }

        var badLedger = Write(badHeader, Sidecar(1, 1), "a\t1\n");
        Check(badLedger, badLedger.LedgerPath, "ledger");
        var badSidecar = Write(ledger, "not json", "a\t1\n");
        Check(badSidecar, badSidecar.SidecarPath, "sidecar");
        var staleSidecar = Write(ledger, Sidecar(2, 1), "a\t1\n");
        Check(staleSidecar, staleSidecar.SidecarPath, "regenerate the sidecar");
        var badFrequency = Write(ledger, Sidecar(1, 1), "a\tmany\n");
        Check(badFrequency, badFrequency.FrequencyPath, "frequency");
    }

    [Fact]
    public void AMistypedAuditDirectoryOrProtectedSetIsRefusedByNameButAbsenceStaysUnmeasured()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);
        var missingAudit = Path.Combine(_root, "audti");
        var missingProtected = Path.Combine(_root, "protcted.tsv");

        var audit = CoverageCommands.Measure(request with { AuditDirectory = missingAudit }, TestActors.Person, NoStore).Refusal;
        var protectedSet = CoverageCommands.Measure(request with { ProtectedSetPath = missingProtected }, TestActors.Person, NoStore).Refusal;

        Assert.Equal(RefusalCodes.CoverageFileUnreadable, audit?.Code);
        Assert.Contains(missingAudit, audit!.Message, StringComparison.Ordinal);
        Assert.Equal(RefusalCodes.CoverageFileUnreadable, protectedSet?.Code);
        Assert.Contains(missingProtected, protectedSet!.Message, StringComparison.Ordinal);
        Assert.True(CoverageCommands.Measure(request, TestActors.Person, NoStore).Succeeded);
    }

    [Fact]
    public void OpenByMechanismIsCappedAtTheTopMechanismsWithAnOtherBucketAndTheTotal()
    {
        var count = CoverageCommands.MechanismCap + 5;
        var rows = Enumerable.Range(0, count).Select(n => Row("w" + n, 2, "Open", cls: "m" + n.ToString("D3"))).ToArray();
        var request = Write(rows, Enumerable.Range(0, count).Select(n => ("w" + n, 2L)).ToArray(), limit: 1);

        var open = Succeeded(CoverageCommands.Measure(request, TestActors.Person, NoStore)).Open;

        Assert.Equal(CoverageCommands.MechanismCap, open.ByMechanism.Count);
        Assert.Equal(count, open.MechanismTotal);
        Assert.Equal(new CoverageMechanismCount(5, 0, 5), open.OtherMechanisms);
        Assert.Equal(["m000", "m001"], open.ByMechanism.Keys.Take(2));
    }

    // A recorded parse per word: parses, none, capped, unsegmentable, timedout, or failed (no line).
    private sealed class Recorded(string identity, Dictionary<string, string> answers) : IRealizesIndexBuilder
    {
        public string Identity { get; } = identity.PadRight(16, '0');

        public List<string[]> Calls { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Calls.Add([.. words]);
            var lines = new StringBuilder();
            foreach (var word in words)
            {
                var kind = answers.GetValueOrDefault(word, "none");
                if (kind == "failed") continue;
                var flags = kind == "capped" ? ",\"capped\":true" : kind == "timedout" ? ",\"timedOut\":true"
                    : kind == "unsegmentable" ? ",\"invalidShape\":true" : "";
                var analyses = kind == "parses" ? "[{\"morphs\":[{\"form\":\"f\",\"msa\":\"m\"}]}]"
                    : kind == "parses2" ? "[{\"morphs\":[{\"form\":\"f1\",\"msa\":\"m\"}]},{\"morphs\":[{\"form\":\"f2\",\"msa\":\"m\"}]}]" : "[]";
                lines.Append($"{{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":\"{word}\"{flags},\"analyses\":{analyses}}}\n");
            }
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-coverage").FullName, "analyses.jsonl");
            File.WriteAllText(path, lines.ToString());
            return path;
        }
    }

    private sealed class Broken : IRealizesIndexBuilder
    {
        public string Identity => "broken-parser-0001";

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            throw new RealizesIndexException("pangloss batch exited 2");
    }

    private sealed class FakeProjector(Func<string> reading) : IReadingProjector
    {
        public string Project(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs) => reading();

        public void Dispose() { }
    }

    // Projects f2 to a second Reading and every other form to the first.
    private sealed class FormProjector : IReadingProjector
    {
        public string Project(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs) =>
            ReadingProjection.SenseFree(morphs[0].Form == "f2" ? Reading(3, 4) : Reading(1, 2));

        public void Dispose() { }
    }

    private CommandOutcome<CoverageResponse> Live(CoverageRequest request, IRealizesIndexBuilder builder, string[] corpusWords)
    {
        var corpus = Path.Combine(_root, "corpus.tsv");
        File.WriteAllText(corpus, string.Concat(corpusWords.Select(word => word + "\t1\n")));
        return CoverageCommands.Coverage(request, TestActors.Person, null, null, default, builder, Path.Combine(_root, "index-cache"),
            _ => CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(corpus, [])),
            _ => CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?>.Success(null));
    }

    private static string[] FiveTypes() =>
    [
        Row("alpha", 5, "Expected", Reading(1, 2)), Row("beta", 4, "Open", cls: "compounding"), Row("gamma", 3, "Unverified"),
        Row("delta", 2, "Expected", Reading(3, 4)), Row("epsilon", 2, "Open"),
    ];

    private static (string, long)[] FiveFrequencies() => [("alpha", 5), ("beta", 4), ("gamma", 3), ("delta", 2), ("epsilon", 2)];

    [Fact]
    public void AnOldLedgerPinReadsCurrentStatesFromTheLiveParseNotStale()
    {
        // Every ledger row is pinned at rev-a, and the live grammar is another revision.
        var request = Write(FiveTypes(), FiveFrequencies());
        var builder = new Recorded("live", new() { ["alpha"] = "parses", ["gamma"] = "parses", ["delta"] = "capped" });

        var report = Succeeded(Live(request, builder, ["alpha", "beta", "gamma", "delta"]));

        Assert.StartsWith("sha256:", report.Measured.GrammarRevision, StringComparison.Ordinal);
        Assert.NotEqual(Revision, report.Measured.GrammarRevision);
        Assert.Equal(Revision, report.Stamp.LedgerRevision);
        Assert.True(report.Measured.IndexBuilt);
        Assert.Equal(4, report.Measured.WordsInIndex);
        Assert.Equal(1, report.Measured.WordsStopped);
        Assert.Equal(0, report.Measured.WordsFailed);
        Assert.Equal(1, report.Measured.TypesNotParsed);
        Assert.Equal(new CoverageTally(1, 5), report.ByState.Expected.Current);
        Assert.Equal(new CoverageTally(1, 3), report.ByState.Unverified.Current);
        Assert.Equal(new CoverageTally(2, 6), report.ByState.Open.Current);
        Assert.Equal(new CoverageTally(1, 2), report.ByState.Open.Stale);
        Assert.Equal(new CoverageMechanismCount(1, 1, 0), report.Open.ByMechanism["compounding"]);
        Assert.Equal(new CoverageMechanismCount(2, 1, 1), report.Open.ByMechanism["unclassified"]);
    }

    [Fact]
    public void AWarmIndexIsLoadedNotRebuiltAndTheSecondRunSaysSo()
    {
        var request = Write(FiveTypes(), FiveFrequencies());
        var builder = new Recorded("warm", new() { ["alpha"] = "parses" });

        Assert.True(Succeeded(Live(request, builder, ["alpha", "beta"])).Measured.IndexBuilt);
        var second = Succeeded(Live(request, builder, ["alpha", "beta"]));

        Assert.False(second.Measured.IndexBuilt);
        Assert.Single(builder.Calls);
    }

    [Fact]
    public void AWordWhoseParseChangedAtTheLiveRevisionMovesState()
    {
        var request = Write([Row("alpha", 5, "Expected", Reading(1, 2)), Row("beta", 4, "Open", cls: "compounding")],
            [("alpha", 5), ("beta", 4)]);

        // Before: alpha still parses, beta still has no reading.
        var before = Succeeded(Live(request, new Recorded("before", new() { ["alpha"] = "parses" }), ["alpha", "beta"]));
        Assert.Equal(new CoverageTally(1, 5), before.ByState.Expected.Current);
        Assert.Equal(new CoverageTally(1, 4), before.ByState.Open.Current);

        // After a grammar change: alpha loses its parse, beta gains one.
        var after = Succeeded(Live(request, new Recorded("after", new() { ["beta"] = "parses" }), ["alpha", "beta"]));

        Assert.Equal(new CoverageTally(1, 5), after.ByState.Lost.Current);
        Assert.Equal(new CoverageTally(0, 0), after.ByState.Expected.Current);
        Assert.Equal(new CoverageTally(1, 4), after.ByState.Unverified.Current);
        Assert.Equal(new CoverageTally(0, 0), after.ByState.Open.Current);
        Assert.Equal(new CoverageTally(0, 0), after.ByState.Lost.Stale);
    }

    [Fact]
    public void AProjectWhoseIndexCannotBeBuiltIsRefusedWithARegisteredCodeNotReportedStale()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);

        var refusal = Live(request, new Broken(), ["alpha", "beta"]).Refusal;

        Assert.Equal(RefusalCodes.CoverageParseUnavailable, refusal?.Code);
        Assert.Contains("pangloss batch exited 2", refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("Next:", refusal.Message, StringComparison.Ordinal);
        Assert.True(RefusalCatalog.Specs.ContainsKey(refusal.Code));
    }

    [Fact]
    public void AMissingParserIsRefusedNotReportedStale()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);
        var corpus = Path.Combine(_root, "corpus.tsv");
        File.WriteAllText(corpus, "alpha\t1\nbeta\t1\n");

        var outcome = CoverageCommands.Coverage(request, TestActors.Person, Path.Combine(_root, "no-such-pangloss"), null, default, null,
            Path.Combine(_root, "index-cache"), _ => CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(corpus, [])),
            _ => CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?>.Success(null));

        Assert.False(outcome.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Refusal!.Message));
        Assert.True(RefusalCatalog.Specs.ContainsKey(outcome.Refusal.Code), outcome.Refusal.Code);
    }

    [Fact]
    public void ADoneTestReadsTheSameLiveParseThatTheStatesDo()
    {
        var request = Write([Row("alpha", 5, "Expected", Reading(1, 2)), Row("beta", 4, "Open", cls: "compounding")],
            [("alpha", 5), ("beta", 4)]);

        var failing = Succeeded(Live(request, new Recorded("done-a", new() { ["alpha"] = "parses" }), ["alpha", "beta"]));
        var passing = Succeeded(Live(request, new Recorded("done-b", new() { ["alpha"] = "parses", ["beta"] = "parses" }), ["alpha", "beta"]));

        Assert.Equal("fail", failing.Done.Accounted.Verdict);
        Assert.Equal(["recurring-open-current"], failing.Done.Accounted.Reasons);
        Assert.Equal("pass", passing.Done.Accounted.Verdict);
    }

    [Fact]
    public void AProjectWithNoCorpusSourceIsRefusedWithACodeWhoseNextStepIsTheSourceVerb()
    {
        var request = Write(TwoTypes(), [("alpha", 3), ("beta", 2)]);

        var refusal = CoverageCommands.Coverage(request, TestActors.Person, null, null, default, new Recorded("none", []), Path.Combine(_root, "index-cache"),
            _ => CommandOutcome<ResolvedCorpus>.Refused(new Refusal(RefusalCodes.CorpusNoSource, FailureReason.InvalidArgument,
                "No corpus: pass --corpus <words.tsv>.")),
            _ => CommandOutcome<IReadOnlyDictionary<string, StoreDisposition>?>.Success(null)).Refusal;

        Assert.Equal(RefusalCodes.CoverageNoCorpusSource, refusal?.Code);
        Assert.DoesNotContain("--corpus", refusal!.Message, StringComparison.Ordinal);
        Assert.NotNull(RefusalCatalog.Specs[RefusalCodes.CoverageNoCorpusSource].Next);
    }

    [Fact]
    public void AWordTheBatchNeverAnsweredIsFailedApartFromOpenAndAStoppedOneIsCountedAsStopped()
    {
        var request = Write(FiveTypes(), FiveFrequencies());
        var builder = new Recorded("failed", new() { ["alpha"] = "parses", ["beta"] = "failed", ["gamma"] = "timedout" });

        var report = Succeeded(Live(request, builder, ["alpha", "beta", "gamma"]));

        Assert.Equal(1, report.Measured.WordsFailed);
        Assert.Equal(1, report.Measured.WordsStopped);
        Assert.Equal(new CoverageTally(1, 4), report.ByState.Failed.Current);
        Assert.Equal(new CoverageTally(1, 3), report.ByState.Open.Current);
        Assert.Equal(new CoverageTally(1, 2), report.ByState.Open.Stale);
        Assert.Equal(1, report.Done.Accounted.Counts["failedTypes"]);
    }

    [Fact]
    public void ALaterRunParsesTheUnansweredWordOnceAndTheTimedOutWordAgainAndKeepsItMarkedWhileItTimesOut()
    {
        var request = Write(FiveTypes(), FiveFrequencies());
        var answers = new Dictionary<string, string> { ["alpha"] = "parses", ["beta"] = "timedout", ["gamma"] = "failed" };
        var builder = new Recorded("marked", answers);

        var first = Succeeded(Live(request, builder, ["alpha", "beta", "gamma"]));
        Assert.True(first.Measured.IndexBuilt);
        Assert.Equal(2, first.Measured.WordsStopped + first.Measured.WordsFailed);

        // A timeout depends on machine load, so the timed-out word is parsed again with the unanswered one.
        answers["gamma"] = "parses";
        var second = Succeeded(Live(request, builder, ["alpha", "beta", "gamma"]));

        Assert.False(second.Measured.IndexBuilt);
        Assert.Equal(2, builder.Calls.Count);
        Assert.Equal(["beta", "gamma"], builder.Calls[1]);
        Assert.Equal((1, 0), (second.Measured.WordsStopped, second.Measured.WordsFailed));
        Assert.Equal(new CoverageTally(0, 0), second.ByState.Failed.Current);

        // Only the word that is still timed out is parsed on the third run.
        var third = Succeeded(Live(request, builder, ["alpha", "beta", "gamma"]));
        Assert.Equal(3, builder.Calls.Count);
        Assert.Equal(["beta"], builder.Calls[2]);
        Assert.False(third.Measured.IndexBuilt);
        Assert.Equal(1, third.Measured.WordsStopped);
    }

    [Fact]
    public void AParsedTypeWhoseReadingChangedIsLostAndOneThatKeptItIsExpected()
    {
        var request = Write([Row("alpha", 5, "Expected", Reading(1, 2)), Row("beta", 4, "Expected", Reading(3, 4))], [("alpha", 5), ("beta", 4)]);
        {
            using var _hook1 = CoverageParse.OpenProjector.Set(_ => new FakeProjector(() => ReadingProjection.SenseFree(Reading(1, 2))));
            var report = Succeeded(Live(request, new Recorded("read", new() { ["alpha"] = "parses", ["beta"] = "parses" }), ["alpha", "beta"]));

            // alpha keeps its Reading; beta parses with alpha's Reading, so its own is lost although it still parses.
            Assert.Equal(new CoverageTally(1, 5), report.ByState.Expected.Current);
            Assert.Equal(new CoverageTally(1, 4), report.ByState.Lost.Current);
        }
    }

    [Fact]
    public void StablePassesFromTheLiveParsesReadingsAndFailsWhenAProtectedReadingIsNoLongerProduced()
    {
        var request = Write([Row("alpha", 5, "Unverified"), Row("beta", 4, "Unverified")], [("alpha", 5), ("beta", 4)]);
        {
            var produced = ReadingProjection.SenseFree(Reading(1, 2));
            using var _hook2 = CoverageParse.OpenProjector.Set(_ => new FakeProjector(() => produced));
            var builder = new Recorded("stable", new Dictionary<string, string> { ["alpha"] = "parses", ["beta"] = "parses" });
            var revision = Succeeded(Live(request, builder, ["alpha", "beta"])).Measured.GrammarRevision;
            string Protect(string betaReading)
            {
                var pairs = LedgerArtifactDigests.SortPairs([("alpha", Reading(1, 2)), ("beta", betaReading)]);
                var path = Path.Combine(_root, "protected.json");
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
                {
                    grammarRevision = revision, digest = LedgerArtifactDigests.ProtectedSet(pairs),
                    pairs = pairs.Select(pair => new { type = pair.Type, reading = pair.Reading }),
                }));
                return path;
            }

            var kept = Succeeded(Live(request with { ProtectedSetPath = Protect(Reading(1, 2)) }, builder, ["alpha", "beta"]));
            Assert.Equal("pass", kept.Done.Stable.Verdict);
            Assert.Equal(2, kept.Done.Stable.Counts["kept"]);

            var lost = Succeeded(Live(request with { ProtectedSetPath = Protect(Reading(9, 10)) }, builder, ["alpha", "beta"]));
            Assert.Equal("fail", lost.Done.Stable.Verdict);
            Assert.Equal(["protected-reading-lost"], lost.Done.Stable.Reasons);
        }
    }

    // An expected_readings cell as a real lane ledger writes it, read by the real ledger reader.
    private const string LaneReading =
        "AaHtvdt96ZkFFSJIr27aTg/AaHtvduBXSNY9tbX7ie1Zg/AaHtvdt_RZ9kNlQRCrA2bQ|AaE6vYyfqAmxxzzU-HkBGw,AaHtvdt_hJObvdNfqwVLzg|" +
        "AaE92rnrwAJLQE6mRNYZtQ=AaE92rn1LpS0rHLVIqrD3A,AaE92rorU_nvDzSl_xBvRg=AaE92ror7655niLXOHzWJA";

    [Fact]
    public void ALedgerReadingInTheFormatTheLanesWriteIsComparedAndAMismatchedProjectionIsUnmeasuredNotLostForEveryType()
    {
        var request = Write([Row("alpha", 5, "Expected", LaneReading), Row("beta", 4, "Expected", LaneReading)], [("alpha", 5), ("beta", 4)]);
        var lane = LedgerTsvReader.Read(Encoding.UTF8.GetBytes(LedgerText(Row("alpha", 5, "Expected", LaneReading)))).Rows[0].ExpectedReadings[0].Canonical;
        {
            // The projector writes the lane's own text: both types are Expected and the Readings were compared.
            using var _hook3 = CoverageParse.OpenProjector.Set(_ => new FakeProjector(() => lane));
            var matched = Succeeded(Live(request, new Recorded("lane", new() { ["alpha"] = "parses", ["beta"] = "parses" }), ["alpha", "beta"]));
            Assert.Equal(new CoverageTally(2, 9), matched.ByState.Expected.Current);
            Assert.Equal(0, matched.Measured.ReadingTypesSetAside);

            // A projector whose format matches no ledger Reading proves nothing: unmeasured with a count, not Lost.
            using var _hook4 = CoverageParse.OpenProjector.Set(_ => new FakeProjector(() => "entry//msa|allomorph|leaf=value"));
            var mismatched = Succeeded(Live(request, new Recorded("lane2", new() { ["alpha"] = "parses", ["beta"] = "parses" }), ["alpha", "beta"]));
            Assert.Equal(new CoverageTally(0, 0), mismatched.ByState.Lost.Current);
            Assert.Equal(new CoverageTally(2, 9), mismatched.ByState.Expected.Current);
            Assert.Equal(2, mismatched.Measured.ReadingTypesSetAside);
        }
    }

    private static RealizesParseIndex IndexOf(params (string Word, IndexedStatus Status, bool Analysed)[] words) => new(words.ToDictionary(
        item => item.Word, item => new IndexedWord(item.Status, item.Analysed ? [new IndexedAnalysis([new IndexedMorph("f", "m")])] : []), StringComparer.Ordinal));

    [Fact]
    public void ACappedOrTimedOutWordWithAnalysesIsPartialAndAFoldedSiblingThatStoppedKeepsTheWholeTypePartial()
    {
        var needs = new HashSet<string>(["a", "b", "c", "d"], StringComparer.Ordinal);
        var checks = CoverageParse.ChecksOf(IndexOf(("a", IndexedStatus.Capped, true), ("b", IndexedStatus.TimedOut, true), ("c", IndexedStatus.Ok, true),
            ("C", IndexedStatus.TimedOut, false), ("d", IndexedStatus.Ok, true), ("D", IndexedStatus.Ok, false)), "lower", "r", needs,
            new FakeProjector(() => "x"));
        Assert.Equal(CheckCompleteness.Partial, checks["a"].Completeness);
        Assert.True(checks["a"].ProvedPresent);
        Assert.Equal(CheckCompleteness.Partial, checks["b"].Completeness);
        Assert.Equal(CheckCompleteness.Partial, checks["c"].Completeness);
        Assert.True(checks["c"].ProvedPresent);
        Assert.Equal(CheckCompleteness.Complete, checks["d"].Completeness);
        Assert.Equal(["x"], checks["d"].ProducedReadings);
    }

    private CommandOutcome<CoverageResponse> LiveForms(CoverageRequest request, string identity, Dictionary<string, string> answers, string[] words)
    {
        using var _hook5 = CoverageParse.OpenProjector.Set(_ => new FormProjector());
        return Live(request, new Recorded(identity, answers), words);
    }

    // Right, partly right, wrong only, not parsed and never answered, in that order.
    private static string[] GoldRows() =>
    [
        Row("alpha", 5, "Expected", Reading(1, 2) + ";" + Reading(3, 4)), Row("beta", 4, "Expected", Reading(1, 2) + ";" + Reading(3, 4)),
        Row("gamma", 3, "Expected", Reading(5, 6)), Row("delta", 2, "Expected", Reading(1, 2)), Row("epsilon", 2, "Expected", Reading(1, 2)),
    ];

    private static Dictionary<string, string> GoldAnswers() => new()
        { ["alpha"] = "parses2", ["beta"] = "parses", ["gamma"] = "parses", ["delta"] = "none", ["epsilon"] = "failed" };

    private static readonly string[] GoldWords = ["alpha", "beta", "gamma", "delta", "epsilon"];

    [Fact]
    public void AmbiguityCountsParsedTypesAndRunningWordsWithTwoReadingsAndNamesItsDenominatorAndRevision()
    {
        var report = Succeeded(LiveForms(Write(GoldRows(), FiveFrequencies()), "amb", GoldAnswers(), GoldWords));
        var ambiguity = report.Ambiguity;

        Assert.Equal(report.Measured.GrammarRevision, ambiguity.GrammarRevision);
        Assert.Equal("types the live parse analysed", ambiguity.Denominator);
        // delta found nothing and epsilon was never answered, so they are outside the denominator, not single.
        Assert.Equal(new CoverageTally(3, 12), ambiguity.All.Parsed);
        Assert.Equal(new CoverageTally(1, 5), ambiguity.All.Ambiguous);
        Assert.Equal(new CoverageTally(2, 7), ambiguity.All.Single);
        Assert.Equal(new CoverageTally(0, 0), ambiguity.All.ReadingsUnmeasured);
        Assert.Equal(new CoverageShare(1d / 3, 5d / 12), ambiguity.All.AmbiguousShare);
        // alpha is Expected; beta and gamma lost an expected Reading, so they are in another state.
        Assert.Equal(new CoverageTally(1, 5), ambiguity.Expected.Ambiguous);
        Assert.Equal(new CoverageShare(1, 1), ambiguity.Expected.AmbiguousShare);
        Assert.Equal(new CoverageTally(0, 0), ambiguity.Unverified.Parsed);
        Assert.Equal(new CoverageShare(null, null), ambiguity.Unverified.AmbiguousShare);
        Assert.Equal(new CoverageTally(2, 7), ambiguity.OtherStates.Parsed);
        Assert.Equal(new CoverageTally(0, 0), ambiguity.OtherStates.Ambiguous);
    }

    [Fact]
    public void ATypeWhoseSearchStoppedWithOneReadingIsUnmeasuredNotSingleAndTwoReadingsStayAmbiguous()
    {
        var needs = new HashSet<string>(StringComparer.Ordinal);
        var checks = CoverageParse.ChecksOf(IndexOf(("a", IndexedStatus.Capped, true), ("b", IndexedStatus.Ok, true), ("c", IndexedStatus.Ok, true),
            ("C", IndexedStatus.TimedOut, false)), "lower", "r", needs, new FormProjector());

        Assert.Equal(AmbiguityClass.Unmeasured, LedgerAccuracy.Ambiguity(checks["a"]));
        Assert.Equal(AmbiguityClass.Single, LedgerAccuracy.Ambiguity(checks["b"]));
        // A folded sibling that stopped with no analysis leaves the count a lower bound.
        Assert.Equal(AmbiguityClass.Unmeasured, LedgerAccuracy.Ambiguity(checks["c"]));
        Assert.Equal(AmbiguityClass.Ambiguous, LedgerAccuracy.Ambiguity(new TypeCheck(CheckCompleteness.Partial, true, DistinctReadings: 2)));
        Assert.Null(LedgerAccuracy.Ambiguity(TypeCheck.Unmeasured));
        Assert.Equal(AmbiguityClass.Unmeasured, LedgerAccuracy.Ambiguity(new TypeCheck(CheckCompleteness.Partial, true)));
    }

    [Fact]
    public void GoldAccuracyPlacesEveryExpectedTypeInOneOutcomeAndKeepsUnmeasuredApartFromWrong()
    {
        var report = Succeeded(LiveForms(Write(GoldRows(), FiveFrequencies()), "gold", GoldAnswers(), GoldWords));
        var gold = report.Gold;
        var set = gold.Set;

        Assert.Equal(report.Measured.GrammarRevision, gold.GrammarRevision);
        Assert.Equal("ledger types with expected Readings", gold.SetDenominator);
        Assert.Equal(new CoverageTally(5, 16), set.Total);
        Assert.Equal(new CoverageTally(1, 5), set.Right);
        Assert.Equal(new CoverageTally(1, 4), set.PartlyRight);
        Assert.Equal(new CoverageTally(1, 3), set.WrongOnly);
        Assert.Equal(new CoverageTally(1, 2), set.NotParsed);
        Assert.Equal(new CoverageTally(1, 2), set.Unmeasured);
        Assert.Equal(new CoverageShare(0.2, 5d / 16), set.RightShare);
        Assert.Equal(new CoverageShare(0.2, 0.25), set.PartlyRightShare);
        Assert.Equal(new CoverageShare(0.2, 0.125), set.UnmeasuredShare);
        Assert.Null(gold.Audit);
    }

    [Fact]
    public void AGoldSetOfNoTypesHasNullSharesNotZero()
    {
        var report = Succeeded(LiveForms(Write([Row("alpha", 3, "Unverified"), Row("beta", 2, "Open")], [("alpha", 3), ("beta", 2)]), "nogold",
            new() { ["alpha"] = "parses", ["beta"] = "none" }, ["alpha", "beta"]));

        Assert.Equal(new CoverageTally(0, 0), report.Gold.Set.Total);
        Assert.Equal(new CoverageShare(null, null), report.Gold.Set.RightShare);
        Assert.Equal(new CoverageShare(null, null), report.Gold.Set.UnmeasuredShare);
    }

    [Fact]
    public void TheAuditSampleGivesSharesOfItsOccurrencesAndIsNullWhenUnusable()
    {
        var request = Write(GoldRows(), FiveFrequencies());
        var revision = Succeeded(LiveForms(request, "audit", GoldAnswers(), GoldWords)).Measured.GrammarRevision;
        var frequency = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(request.FrequencyPath))).ToLowerInvariant();
        var ids = Enumerable.Range(0, DoneVerdict.MinimumSample + 500).Select(n => "occ-" + n).ToArray();
        var outcomes = ids.Select((id, n) => new AuditOutcome(id, n < 1950 ? "right" : n < 1960 ? "partly-right" : n < 1980 ? "wrong-only" : n < 1990 ? "miss" : "unmeasured"))
            .Where(item => item.Outcome != "unmeasured").ToArray();
        var directory = Path.Combine(_root, "audit");
        AuditSampleWriter.Write(directory, new("members", frequency, Pin, "seeded-shuffle", 42, "scorer", "1", "ref-rev", "ref-digest", ["s1"]),
            ids, ids.Select((id, n) => (id, n)).ToDictionary(item => item.id, item => "word-" + item.n / 2, StringComparer.Ordinal), revision, outcomes);

        var report = Succeeded(LiveForms(request with { AuditDirectory = directory }, "audit", GoldAnswers(), GoldWords));

        Assert.NotNull(report.Gold.Audit);
        var audit = report.Gold.Audit!.Occurrences;
        Assert.Equal(2000, audit.Total);
        Assert.Equal((1950, 10, 20, 10, 10), (audit.Right, audit.PartlyRight, audit.WrongOnly, audit.Miss, audit.Unmeasured));
        Assert.Equal(0.975, audit.RightShare, 6);
        Assert.Equal(0.005, audit.PartlyRightShare, 6);
        var types = report.Gold.Audit.Types!;
        Assert.Equal((1000, 975, 5, 10, 5, 5), (types.Total, types.Right, types.PartlyRight, types.WrongOnly, types.Miss, types.Unmeasured));
        Assert.Equal(0.005, types.PartlyRightShare, 6);
        Assert.Null(report.Gold.Audit.TypesUnavailable);
        Assert.Equal(0.01, audit.WrongOnlyShare, 6);
        Assert.Equal(0.005, audit.UnmeasuredShare, 6);
        Assert.Equal(revision, report.Gold.GrammarRevision);
    }
}
