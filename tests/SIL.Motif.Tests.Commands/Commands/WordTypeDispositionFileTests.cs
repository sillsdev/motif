using System.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>wordform dispose --from-file</c>: the three formats, per-row refusals, Draft staging and dry run.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class WordTypeDispositionFileTests
{
    private const string LedgerHeader = "word\ttokens\tstate\texpected_readings\tclass\tevidence\tprovenance\tgrammar_revision";
    private readonly string _project;
    private readonly string _root;
    private int _drafts;

    public WordTypeDispositionFileTests(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        _project = cache.ProjectId.Path;
        _root = Path.GetDirectoryName(_project)!;
    }

    private static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    private string Write(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string NewDraft()
    {
        var name = $"file-{_drafts++}";
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, "1.0", name, "Dispositions"), TestActors.Person).Succeeded);
        return name;
    }

    private void Apply(string draft)
    {
        Assert.True(DraftRationale.Write(_project, "1.0", draft, "Disposition file test.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_project, "1.0", draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(_project, "1.0", finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(_root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project, "1.0", finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private CommandOutcome<DisposeFromFileResponse> TryFile(string path, string? format = null, bool replace = false,
        bool dryRun = false, bool detail = false, string? draft = null) =>
        WordTypeDispositionCommands.RecordFromFile(new DisposeFromFileRequest(_project, "1.0", path, format, replace, dryRun,
            detail, "lane", DraftName: dryRun ? null : draft ?? NewDraft()), TestActors.Person);

    private DisposeFromFileResponse Disposed(string path, string? format = null, bool replace = false, bool dryRun = false,
        bool detail = false)
    {
        var draft = dryRun ? null : NewDraft();
        var outcome = TryFile(path, format, replace, dryRun, detail, draft);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        if (!dryRun && outcome.Value!.Written) Apply(draft!);
        return outcome.Value!;
    }

    private WordTypeDisposition? Standing(string form)
    {
        var shown = WordTypeDispositionCommands.Show(new ShowDispositionRequest(_project, "1.0", form));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return shown.Value!.Current;
    }

    [Fact]
    public void ATsvWithAHeaderInAnyColumnOrderIsStagedAppliedAndReadBack()
    {
        var path = Write("d.tsv", "evidence\tform\tcategory\tintended\n" +
            "quoted English\tokay\tother-language\t\n" +
            "typo in 1998\trecieve\tmisspelling\treceive\n");

        var response = Disposed(path);

        Assert.Equal(("tsv", 2, 2, true), (response.Format, response.Rows, response.Added, response.Written));
        Assert.Equal(("other-language", "quoted English", "person"),
            (Standing("okay")!.Category, Standing("okay")!.Evidence, Standing("okay")!.RecordedBy));
        Assert.Equal("receive", Standing("recieve")!.Intended);
    }

    [Fact]
    public void ATsvWithNoHeaderReadsFormCategoryIntendedEvidence()
    {
        var response = Disposed(Write("d.tsv", "okay\tother-language\t\tquoted\nrecieve\tmisspelling\treceive\ttypo\n"));

        Assert.Equal((2, 2), (response.Rows, response.Added));
        Assert.Equal("typo", Standing("recieve")!.Evidence);
    }

    [Fact]
    public void AJsonlFileIsRecordedAndDetected()
    {
        var path = Write("d.jsonl",
            "{\"form\":\"okay\",\"category\":\"other-language\",\"evidence\":\"quoted\"}\n\n" +
            "{\"form\":\"recieve\",\"category\":\"misspelling\",\"intended\":\"receive\",\"evidence\":\"typo\"}\n");

        var response = Disposed(path);

        Assert.Equal(("jsonl", 2, 2), (response.Format, response.Rows, response.Added));
        Assert.Equal("receive", Standing("recieve")!.Intended);
    }

    [Fact]
    public void ALedgerReadsItsDispositionRowsRefusesNameAndLoanAndLeavesOthers()
    {
        var path = Write("ledger.tsv", Lines(
            LedgerHeader,
            "alpha\t24\tDisposition\t\tname\tA name.\tp\tabc",
            "beta\t90\tExpected\t\t\t\tp\tabc",
            "gammm\t7\tDisposition\t\tmisspelling\tintended=gamma; other | prior: x\tp\tabc",
            "delt\t4\tDisposition\t\tmisspelling\tintended=delta | one token\tp\tabc",
            "eps\t9\tOpen\t\t\t\tp\tabc",
            "a1\t3\tDisposition\t\tartifact\tOCR fragment\tp\tabc",
            "zeta\t30\tDisposition\t\tloan\tborrowed\tp\tabc"));

        var response = Disposed(path, detail: true);

        Assert.Equal(("ledger", 5, 2, 3, 2), (response.Format, response.Rows, response.Added, response.Refused, response.Skipped));
        Assert.Equal([2, 4, 8], response.Refusals.Select(r => r.Row));
        Assert.Null(Standing("alpha"));
        Assert.Null(Standing("zeta"));
        Assert.Equal("one token", Standing("delt")!.Evidence);
        Assert.Equal("non-word", Standing("a1")!.Category);
    }

    [Fact]
    public void RefusalsAreCollectedWithTheirLineNumbersAndTheAcceptedRowIsStillStaged()
    {
        Disposed(Write("seed.tsv", Lines("form\tcategory\tevidence", "okay\tother-language\tquoted")));
        var path = Write("d.tsv", Lines(
            "form\tcategory\tintended\tevidence",
            "etc\tabbreviation\t\tshort",
            "Bad\tplace\t\tfine",
            "recieve\tmisspelling\t\ttypo",
            "\tnumeral\t\tempty form",
            "okay\tabbreviation\t\tcontradiction",
            "two words\tnumeral\t\tspace",
            "NoEvidence\tnumeral\t\t",
            "Other\tnumeral\tx\tintended on a numeral"));

        var response = Disposed(path, detail: true);

        Assert.True(response.Written);
        Assert.Equal(7, response.Refused);
        Assert.Equal([3, 4, 5, 6, 7, 8, 9], response.Refusals.Select(r => r.Row));
        Assert.Equal(RefusalCodes.DispositionContradiction, response.Refusals.Single(r => r.Row == 6).Code);
        Assert.Equal(RefusalCodes.DispositionInvalid, response.Refusals.Single(r => r.Row == 3).Code);
        Assert.NotNull(Standing("etc"));
        Assert.Equal("other-language", Standing("okay")!.Category);
    }

    [Fact]
    public void ADryRunGivesTheSameResultsAsTheRealRunAndWritesNothing()
    {
        Disposed(Write("seed.tsv", "form\tcategory\tevidence\nokay\tother-language\tquoted\n"));
        var path = Write("d.tsv", Lines("form\tcategory\tevidence", "okay\tabbreviation\tx", "etc\tabbreviation\ty", "Bad\tplace\tz"));

        var dry = Disposed(path, dryRun: true, detail: true);
        Assert.False(dry.Written);
        Assert.Null(Standing("etc"));

        var real = Disposed(path, detail: true);
        Assert.Equal(dry.Results.Select(r => (r.Row, r.Result, r.Reason)), real.Results.Select(r => (r.Row, r.Result, r.Reason)));
        Assert.Equal((dry.Added, dry.Refused), (real.Added, real.Refused));
        Assert.NotNull(Standing("etc"));
    }

    [Fact]
    public void AContradictionIsRefusedWithoutReplaceAndReplacedWithIt()
    {
        Disposed(Write("seed.tsv", "form\tcategory\tevidence\nokay\tother-language\tquoted\n"));
        var path = Write("d.tsv", Lines("form\tcategory\tevidence", "okay\tabbreviation\tshort", "etc\tnumeral\tcount"));

        var refused = Disposed(path);
        Assert.Equal((true, 1), (refused.Written, refused.Refused));
        Assert.NotNull(Standing("etc"));
        Assert.Equal("other-language", Standing("okay")!.Category);

        var replaced = Disposed(path, replace: true);
        Assert.Equal((true, 0, 1, 0), (replaced.Written, replaced.Added, replaced.Replaced, replaced.Refused));
        Assert.Equal("abbreviation", Standing("okay")!.Category);
    }

    [Fact]
    public void RunningTheSameFileAgainChangesNothingAndNewEvidenceIsAppended()
    {
        var path = Write("d.tsv", "form\tcategory\tevidence\nokay\tother-language\tquoted\n");
        Disposed(path);

        var same = Disposed(path);
        Assert.Equal((0, 1, 0, false), (same.Added, same.Unchanged, same.EvidenceExtended, same.Written));

        var more = Disposed(Write("e.tsv", "form\tcategory\tevidence\nokay\tother-language\tseen again\n"));
        Assert.Equal((1, 1), (more.Unchanged, more.EvidenceExtended));
        Assert.Equal("quoted | seen again", Standing("okay")!.Evidence);
    }

    [Fact]
    public void MissingDraftWithoutDryRunIsRefused()
    {
        var path = Write("d.tsv", "form\tcategory\tevidence\nokay\tother-language\tquoted\n");
        var refused = WordTypeDispositionCommands.RecordFromFile(
            new DisposeFromFileRequest(_project, "1.0", path), TestActors.Person);

        Assert.Equal(RefusalCodes.DispositionInvalid, refused.Refusal!.Code);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("form\tcategory\n", "header")]
    [InlineData("form\tcategory\tevidence\n", "no rows")]
    public void AFileThatCannotBeReadAtAllIsRefusedWhole(string text, string why)
    {
        var outcome = TryFile(Write("d.tsv", text));

        Assert.False(outcome.Succeeded, why);
        Assert.Equal(RefusalCodes.DispositionInvalid, outcome.Refusal!.Code);
        Assert.False(TryFile(Path.Combine(_root, "absent.tsv")).Succeeded);
        Assert.False(TryFile(Write("x.tsv", "a\tb\n"), format: "yaml").Succeeded);
    }

    [Fact]
    public void AFileOverTheRowOrByteCapIsRefusedByCodeAndNothingIsStaged()
    {
        var tooManyRows = Write("rows.tsv", "form\tcategory\tevidence\n" +
            string.Concat(Enumerable.Range(0, DispositionFileReader.MaxRows + 1).Select(i => $"w{i}\tnumeral\te\n")));
        var rows = TryFile(tooManyRows, dryRun: true);
        Assert.Equal(RefusalCodes.DispositionFileTooLarge, rows.Refusal!.Code);
        Assert.Contains("50,000", rows.Refusal.Message, StringComparison.Ordinal);

        var bigPath = Path.Combine(_root, "big.tsv");
        File.WriteAllText(bigPath, "form\tcategory\tevidence\nA\tnumeral\t" + new string('x', (int)DispositionFileReader.MaxBytes));
        var big = TryFile(bigPath, dryRun: true);
        Assert.Equal(RefusalCodes.DispositionFileTooLarge, big.Refusal!.Code);
        Assert.Contains("20 MB", big.Refusal.Message, StringComparison.Ordinal);
        Assert.Null(Standing("w0"));
    }

    [Fact]
    public void AnAgentFileRefusesChangingOrExtendingAPersonsStandingDisposition()
    {
        Disposed(Write("seed.tsv", Lines("form\tcategory\tevidence", "okay\tother-language\tquoted")));
        var draft = NewDraft();
        var path = Write("agent.tsv", Lines(
            "form\tcategory\tevidence",
            "okay\tabbreviation\tshort",
            "etc\tnumeral\tcount"));

        var outcome = WordTypeDispositionCommands.RecordFromFile(new DisposeFromFileRequest(
            _project, "1.0", path, Replace: true, AllRows: true, RecordedBy: "Motif assistant", DraftName: draft),
            TestActors.Mcp);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal((1, 1), (outcome.Value!.Added, outcome.Value.Refused));
        Assert.Equal("contradicts", outcome.Value.Results.Single(row => row.Form == "okay").Result);
        Assert.Equal(RefusalCodes.DispositionContradiction, Assert.Single(outcome.Value.Refusals).Code);
    }
}
