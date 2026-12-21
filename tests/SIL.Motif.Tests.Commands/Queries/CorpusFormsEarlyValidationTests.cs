using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands;

/// <summary>Every refusal that needs no grammar is made before a Proposal's grammar is built or any parse starts (#1139).</summary>
public sealed class CorpusFormsEarlyValidationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("early-validation").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class CountingBuilder : IRealizesIndexBuilder
    {
        public string Identity { get; } = "early-validation".PadRight(16, '0');

        public int Calls { get; private set; }

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Calls++;
            var path = Path.Combine(Directory.CreateTempSubdirectory("early-validation-analyses").FullName, "analyses.jsonl");
            System.IO.File.WriteAllText(path, "");
            return path;
        }
    }

    private string File(string name)
    {
        var path = Path.Combine(_folder, name);
        System.IO.File.WriteAllText(path, name);
        return path;
    }

    private string Corpus()
    {
        var path = Path.Combine(_folder, "words.tsv");
        System.IO.File.WriteAllText(path, "one\t1\ntwo\t2\n");
        return path;
    }

    // Each case is a request a person could type that must be refused whatever the states resolve to.
    public static TheoryData<string, string?, string?, string?, int?, long?, bool> Bad => new()
    {
        { "unsupported operator", "form != x", null, null, null, null, false },
        { "unparsable expression", "form is", null, null, null, null, false },
        { "bad group-by", "change.kind not \"same\"", null, "nonsense", null, null, false },
        { "zero sample", "change.kind not \"same\"", null, null, 0, null, false },
        { "seed without sample", "change.kind not \"same\"", null, null, null, 7L, false },
        { "vs term without vs", "vs.form is one", null, null, null, null, true },
        { "unknown column", "nosuchcolumn is one", null, null, null, null, false },
        { "operator the column cannot take", "tokens ~ 3", null, null, null, null, false },
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public void A_bad_flag_or_expression_is_refused_before_the_proposal_is_resolved_or_anything_is_parsed(
        string name, string? where, string? @out, string? groupBy, int? sample, long? seed, bool noVs)
    {
        var builder = new CountingBuilder();
        // A Proposal id with a project that has no store would, if it were resolved, refuse as unavailable instead.
        var request = new CorpusFormsRequest(Corpus(), where, ProjectPath: Path.Combine(_folder, "missing.fwdata"), GroupBy: groupBy, Sample: sample, Seed: seed, Out: @out,
            At: "01JPROPOSAL000000000000000", Vs: noVs ? null : "baseline");
        var outcome = CorpusQueryCommand.Forms(request, TestActors.Person, null, default, builder, Path.Combine(_folder, "cache"));
        Assert.False(outcome.Succeeded, name);
        Assert.Equal(0, builder.Calls);
        var direct = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), where, GrammarPath: File("g.fwdata"), GroupBy: groupBy, Sample: sample, Seed: seed, Out: @out,
            BaselineGrammarPath: noVs ? null : File("b.fwdata")), TestActors.Person, null, default, new CountingBuilder(), Path.Combine(_folder, "cache"));
        Assert.Equal(direct.Refusal!.Code, outcome.Refusal!.Code);
        Assert.Equal(direct.Refusal.Message, outcome.Refusal.Message);
    }

    // One block of code does both passes; this holds them to the same answer.
    [Theory]
    [MemberData(nameof(Bad))]
    public void The_early_refusal_is_the_one_the_resolved_request_gets(
        string name, string? where, string? @out, string? groupBy, int? sample, long? seed, bool noVs)
    {
        var at = File("at.fwdata");
        var vs = File("vs.fwdata");
        var builder = new CountingBuilder();
        var cache = Path.Combine(_folder, "cache");
        var states = new CorpusFormsRequest(Corpus(), where, GroupBy: groupBy, Sample: sample, Seed: seed, Out: @out, At: "file:" + at, Vs: noVs ? null : "file:" + vs);
        var direct = new CorpusFormsRequest(Corpus(), where, GrammarPath: at, GroupBy: groupBy, Sample: sample, Seed: seed, Out: @out, BaselineGrammarPath: noVs ? null : vs);
        var early = CorpusQueryCommand.Forms(states, TestActors.Person, null, default, builder, cache);
        Assert.Equal(0, builder.Calls);
        var late = CorpusQueryCommand.Forms(direct, TestActors.Person, null, default, new CountingBuilder(), cache);
        Assert.False(early.Succeeded, name);
        Assert.False(late.Succeeded, name);
        Assert.Equal(late.Refusal!.Code, early.Refusal!.Code);
        Assert.Equal(late.Refusal.Message, early.Refusal.Message);
    }

    [Fact]
    public void An_unknown_where_column_names_change_kind_only_when_there_is_no_vs()
    {
        Refusal Refuse(bool withVs) => CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "nosuchcolumn is x", GrammarPath: File("g.fwdata"),
            BaselineGrammarPath: withVs ? File("b.fwdata") : null), TestActors.Person, null, default, new CountingBuilder(), Path.Combine(_folder, "cache")).Refusal!;

        var without = Refuse(withVs: false).Message;
        var with = Refuse(withVs: true).Message;

        Assert.Contains("and change.kind with --vs", without, StringComparison.Ordinal);
        Assert.Contains("change.kind", with, StringComparison.Ordinal);
        Assert.DoesNotContain("and change.kind with --vs", with, StringComparison.Ordinal);
    }

    [Fact]
    public void An_existing_out_file_without_force_is_refused_before_the_proposal_is_resolved_or_anything_is_parsed()
    {
        var existing = File("rows.jsonl");
        var builder = new CountingBuilder();
        var cache = Path.Combine(_folder, "cache");
        var early = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change.kind not \"same\"", ProjectPath: Path.Combine(_folder, "missing.fwdata"), Out: existing,
            At: "01JPROPOSAL000000000000000", Vs: "baseline"), TestActors.Person, null, default, builder, cache);
        var late = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change.kind not \"same\"", GrammarPath: File("g.fwdata"), Out: existing,
            BaselineGrammarPath: File("b.fwdata")), TestActors.Person, null, default, new CountingBuilder(), cache);
        Assert.False(early.Succeeded);
        Assert.Equal(late.Refusal!.Code, early.Refusal!.Code);
        Assert.Equal(late.Refusal.Message, early.Refusal.Message);
        Assert.Contains("exists", early.Refusal.Message);
        Assert.Equal(0, builder.Calls);
    }

    [Fact]
    public void A_state_pair_that_cannot_compare_is_refused_before_the_project_is_read()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), "change.kind not \"same\"", At: "draft:x", Vs: "baseline"), TestActors.Person, null, default,
            new CountingBuilder(), Path.Combine(_folder, "cache"));
        Assert.Equal(RefusalCodes.QueryStateInvalid, outcome.Refusal!.Code);
    }

    // A false refusal here would reject a request the real path accepts, so every state mode is held to a pass.
    [Fact]
    public void A_valid_request_in_every_state_mode_passes_the_early_check()
    {
        var corpus = Corpus();
        var approved = File("approved.jsonl");
        System.IO.File.WriteAllText(approved, "{\"type\": \"one\", \"readings\": [{\"gloss\": \"a\", \"class\": \"correct\"}]}\n");
        var project = Path.Combine(_folder, "p.fwdata");
        const string change = "change.kind not \"same\"";
        var requests = new Dictionary<string, CorpusFormsRequest>
        {
            ["draft"] = new(corpus, null, ProjectPath: project, At: "draft:Plan"),
            ["retire"] = new(corpus, null, ProjectPath: project, At: "retire:entry:6f9619ff-8b86-d011-b42d-00c04fc964ff"),
            ["vs approved"] = new(corpus, null, ProjectPath: project, At: "baseline", Vs: "approved:" + approved) { ApprovedVs = true },
            ["file and file"] = new(corpus, change, At: "file:" + File("a.fwdata"), Vs: "file:" + File("b.fwdata")),
            ["change column with vs"] = new(corpus, change, ProjectPath: project, At: "01JPROPOSAL000000000000000", Vs: "baseline"),
            ["vs term"] = new(corpus, "vs.parse.state = none and readings > 0", ProjectPath: project, At: "01JPROPOSAL000000000000000", Vs: "baseline"),
            ["trial and baseline with out"] = new(corpus, change, ProjectPath: project, At: "trial:abc", Vs: "baseline", Out: Path.Combine(_folder, "new-rows.jsonl")),
            ["existing out with force"] = new(corpus, change, ProjectPath: project, At: "baseline", Vs: "trial:abc", Out: File("kept.jsonl"), Force: true),
        };
        foreach (var (name, request) in requests)
        {
            var early = CorpusQueryCommand.CheckEarly(request, TestActors.Person);
            Assert.True(early.Succeeded, name + ": " + early.Refusal?.Message);
        }
    }

    [Fact]
    public void An_out_name_that_is_not_a_path_is_a_refusal_not_an_exception()
    {
        var outcome = CorpusQueryCommand.CheckEarly(new CorpusFormsRequest(Corpus(), "change.kind not \"same\"", At: "baseline", Vs: "trial:abc", Out: "bad\0name"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("not a usable file name", outcome.Refusal!.Message);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("junk")]
    public void A_rate_that_is_not_a_positive_finite_number_gives_no_estimate(string content)
    {
        var rate = Path.Combine(_folder, RealizesParseIndexCache.BuildRateFile);
        System.IO.File.WriteAllText(rate, content);
        Assert.Contains("no estimate", RealizesParseIndexCache.EstimateText(rate, 154_004));
    }

    [Fact]
    public void The_build_notice_gives_no_estimate_until_a_build_is_measured_and_then_the_measured_rate()
    {
        var rate = Path.Combine(_folder, RealizesParseIndexCache.BuildRateFile);
        Assert.Contains("no estimate", RealizesParseIndexCache.EstimateText(rate, 154_004));
        System.IO.File.WriteAllText(rate, "0.005");
        var text = RealizesParseIndexCache.EstimateText(rate, 154_004);
        Assert.Contains("about 12.8 min", text);
        System.IO.File.WriteAllText(rate, "0.0005");
        Assert.Contains("about 2 s", RealizesParseIndexCache.EstimateText(rate, 3000));
        Assert.Contains("5.0 ms per word type", text);
    }
}
