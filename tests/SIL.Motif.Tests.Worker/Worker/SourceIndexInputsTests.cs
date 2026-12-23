using SIL.Motif.Host;
using SIL.Motif.Worker.Sources;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>The project digest ignores only what the Source index never reads, and says nothing when in doubt.</summary>
public sealed class SourceIndexInputsTests : IDisposable
{
    private readonly string _path = MachineScope.UniqueScratch("motif-inputs-", ".fwdata");

    [Theory]
    [InlineData("LexEntry")]
    [InlineData("MoStemAllomorph")]
    [InlineData("PhPhoneme")]
    [InlineData("FsFeatStruc")]
    [InlineData("PartOfSpeech")]
    [InlineData("CmSemanticDomain")]
    public void GrammarAndLexiconObjectsAreNotInputs(string unread) => Same(File(unread, "one"), File(unread, "two"));

    [Theory]
    [InlineData("Segment")]
    [InlineData("WfiAnalysis")]
    [InlineData("CmPossibility")]
    [InlineData("LangProject")]
    [InlineData("SomethingNew")]
    public void EveryOtherObjectIsAnInput(string read) =>
        Assert.NotEqual(Digest(File(read, "one")), Digest(File(read, "two")));

    [Fact]
    public void AnAddedGrammarObjectChangesNothing() =>
        Same(File("Segment", "one"), File("Segment", "one")
            .Replace("</languageproject>", "<rt class=\"LexEntry\" guid=\"2\">\n</rt>\n</languageproject>"));

    [Fact]
    public void AModificationDateAloneChangesNothing() =>
        Same(File("LangProject", "<DateModified val=\"1\" />"), File("LangProject", "<DateModified val=\"2\" />"));

    [Fact]
    public void AnObjectLargerThanTheReadBufferIsStillAnInput() => Assert.NotEqual(
        Digest(File("Segment", new string('a', 3 << 20) + "one")), Digest(File("Segment", new string('a', 3 << 20) + "two")));

    [Theory]
    [InlineData("<languageproject>\n<rt class=\"LexEntry\" guid=\"1\">\n<!-- </rt> -->\n</rt>\n</languageproject>\n")]
    [InlineData("<languageproject>\n<rt class=\"Segment\" guid=\"1\">\n</rt>\n")]
    [InlineData("<languageproject>\n<rt class=\"Segment\" guid=\"1\">\n</languageproject>\n")]
    [InlineData("<languageproject>\n<rt guid=\"1\">\n</rt>\n</languageproject>\n")]
    [InlineData("<languageproject>\n</languageproject>\n")]
    public void AnythingUnexpectedIsNoDigest(string content) => Assert.Null(Digest(content));

    private void Same(string one, string other)
    {
        var digest = Digest(one);
        Assert.NotNull(digest);
        Assert.Equal(digest, Digest(other));
    }

    private static string File(string type, string content) =>
        $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<languageproject version=\"7\">\n<rt class=\"Text\" guid=\"0\">\n</rt>\n" +
        $"<rt class=\"{type}\" guid=\"1\">\n{content}\n</rt>\n</languageproject>\n";

    private string? Digest(string content)
    {
        System.IO.File.WriteAllText(_path, content);
        return SourceIndexInputs.Project(_path, "sidecars");
    }

    public void Dispose() => System.IO.File.Delete(_path);
}
