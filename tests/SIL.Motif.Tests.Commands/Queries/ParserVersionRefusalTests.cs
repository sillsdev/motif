using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

public sealed class ParserVersionRefusalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-version-refusal-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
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
    public void APhonQueryOnAStalledParserIsRefusedWithTheProbeReason()
    {
        var parser = StalledParser("phon");
        var grammar = Path.Combine(_root, "grammar.json");
        File.WriteAllText(grammar, "{}");

        var outcome = PhonMatchers.ForGrammar(grammar, parser);

        var refusal = Assert.IsType<SIL.Motif.Contract.Responses.Refusal>(outcome.Refusal);
        Assert.Equal(RefusalCodes.WordTraceParserUnavailable, refusal.Code);
        Assert.Contains(Path.GetFileName(parser), refusal.Message);
        Assert.Contains("0.3 s", refusal.Message);
        Assert.Contains("the query was not run", refusal.Message);
    }

    [Fact]
    public void ARealizesQueryOnAStalledParserIsRefusedWithTheProbeReason()
    {
        var parser = StalledParser("realizes");
        var grammar = Path.Combine(_root, "grammar.json");
        File.WriteAllText(grammar, "{}");

        var refused = Assert.Throws<QueryRefusalException>(() => new ResidentRealizesGrammar(grammar, parser));

        Assert.Equal(RefusalCodes.WordTraceParserUnavailable, refused.Refusal.Code);
        Assert.Contains(Path.GetFileName(parser), refused.Refusal.Message);
        Assert.Contains("did not finish within 0.3 s", refused.Refusal.Message);
    }
}
