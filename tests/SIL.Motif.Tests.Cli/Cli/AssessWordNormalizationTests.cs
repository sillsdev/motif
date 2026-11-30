using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Issue #313: <c>assess --json</c> emitted NFD words, so a caller's NFC copy of them missed about 18% of words.</summary>
public sealed class AssessWordNormalizationTests
{
    private static readonly string[] Words = ["கொ", "கோ", "கௌ", "கொண்டு", "கை", "plain"];

    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    private static BaselineToken Token() => new("project", "sha256:" + new string('a', 64), "1",
        "2026-11-07T00:00:00Z", "sha256:" + new string('b', 64));

    // The run holds its words decomposed, as Selection does.
    private static AssessCommandResponse Response() => new(new BaselineCaptureResponse(Token(), "project", DateTimeOffset.UtcNow,
        false, true), new SelectionProjection([.. Words.Select(Nfd)], []), ["assessment"], "complete")
    {
        Words = [.. Words.Select(word => new AssessmentWordResult(Nfd(word), "analysed", false, "Search completed", 1, null))],
    };

    [Fact]
    public void TheWordsAssessWritesAreComposedAndMatchTheCallersCopyOfThem()
    {
        var shown = new StringWriter();
        OutputText.Displaying(shown).Write(CommandTextRenderer.Render(CommandOutcome<AssessCommandResponse>.Success(Response()), true).Output);
        var emitted = JsonNode.Parse(shown.ToString())!["words"]!.AsArray().Select(row => row!["word"]!.GetValue<string>()).ToArray();

        Assert.Equal(Words, emitted);
        // Feeding the emitted words back, in either form, finds every word the run measured.
        var measured = Response().Words.Select(row => row.Word).ToHashSet(StringComparer.Ordinal);
        foreach (var form in new Func<string, string>[] { word => word, Nfd })
        {
            var back = WordListFile.ResolveWithCounts([.. emitted.Select(form)], null).Value!.Words;
            // The consumers match on NFD, whatever form the list was typed in.
            Assert.Equal(Words.Length, back.Count(word => measured.Contains(Nfd(word))));
        }
    }

    [Fact]
    public void TheRendererItselfWritesComposedWordsWithoutTheCliWriter()
    {
        var json = CommandTextRenderer.Render(CommandOutcome<AssessCommandResponse>.Success(Response()), true).Output;
        var emitted = JsonNode.Parse(json)!["words"]!.AsArray().Select(row => row!["word"]!.GetValue<string>()).ToArray();
        Assert.Equal(Words, emitted);
    }
}
