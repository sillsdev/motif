using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Phon;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

public sealed class ParserVersionNoteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-version-note-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        // A killed stalled parser can still hold its executable for a moment (Windows refuses the delete); the folder is temporary.
        try { Directory.Delete(_root, true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A parser whose --version outlasts a short cap, its timeout already remembered.</summary>
    private string StalledParser(string name)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, name));
        FakeParser.BehaveInPhasesBesideExecutable(parser, "version", new { DelayMilliseconds = 5000 });
        Assert.Equal("unavailable", ParserExecutableIdentity.CheckVersion(parser, TimeSpan.FromMilliseconds(300)).Version);
        return parser;
    }

    [Fact]
    public void APhonQueryOnAStalledParserRunsAndItsReportWarnsOfTheUnknownVersion()
    {
        var parser = StalledParser("phon");
        var grammar = Path.Combine(_root, "grammar.json");
        File.WriteAllText(grammar, "{}");

        var matcher = PhonMatchers.ForGrammar(grammar, parser).Value!;

        Assert.Equal("unavailable", matcher.ParserVersion);
        var warning = Assert.IsType<string>(matcher.VersionWarning);
        Assert.Contains(Path.GetFileName(parser), warning);
        Assert.Contains("labelled \"unavailable\"", warning);
        var report = new PhonSession(matcher).Report;
        Assert.Contains(warning, report.Warnings!);
    }

    [Fact]
    public void ARealizesQueryOnAStalledParserStillConstructs()
    {
        var parser = StalledParser("realizes");
        var grammar = Path.Combine(_root, "grammar.json");
        File.WriteAllText(grammar, "{}");

        var realizes = new ResidentRealizesGrammar(grammar, parser);

        Assert.NotNull(realizes);
    }

    [Fact]
    public void AGenerateBatchAnswerCarriesTheVersionWarningAndARefusalPassesThrough()
    {
        var response = new GenerateBatchResponse("s", "o", 0, new Dictionary<string, int>(), new Dictionary<string, int>(), 0, 0,
            [], [], true, "h", "unavailable", "baseline");

        var warned = GenerateBatchQuery.WithVersionWarning(CommandOutcome<GenerateBatchResponse>.Success(response), "slow");

        Assert.Equal(["slow"], warned.Value!.Warnings);
        Assert.Null(GenerateBatchQuery.WithVersionWarning(CommandOutcome<GenerateBatchResponse>.Success(response), null).Value!.Warnings);
        var refused = CommandOutcome<GenerateBatchResponse>.Refused(new Refusal("x", FailureReason.Refused, "m"));
        Assert.Same(refused, GenerateBatchQuery.WithVersionWarning(refused, "slow"));
    }
}
