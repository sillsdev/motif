using System.IO;
using SIL.Motif.Commands.Queries;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The planner's candidate forms are the project's text, NFC, so the corpus weight and the edge segment see whole letters.</summary>
public sealed class RealizesLexiconNormalizationTests : IDisposable
{
    private const string Nfc = "\u010d\u00e1hci", Nfd = "c\u030ca\u0301hci";

    private readonly string _folder = Directory.CreateTempSubdirectory("realizes-lexicon").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData(Nfc)]
    [InlineData(Nfd)]
    public void AMarkedStemIsAWholeLetterAtItsEdgeAndTakesTheCorpusWeightWhicheverSpellingTheProjectHolds(string written)
    {
        var path = Path.Combine(_folder, "p.fwdata");
        File.WriteAllText(path, $"""
            <languageproject>
            <rt class="LexEntry" guid="11111111-1111-1111-1111-111111111111"><LexemeForm><objsur guid="22222222-2222-2222-2222-222222222222" t="o"/></LexemeForm></rt>
            <rt class="MoStemAllomorph" guid="22222222-2222-2222-2222-222222222222" ownerguid="11111111-1111-1111-1111-111111111111"><Form><AUni ws="x">{written}</AUni></Form><MorphType><objsur guid="d7f713e8-e8cf-11d3-9764-00c04f186933" t="r"/></MorphType></rt>
            <rt class="MoStemMsa" guid="33333333-3333-3333-3333-333333333333" ownerguid="11111111-1111-1111-1111-111111111111"/>
            </languageproject>
            """);

        var candidate = Assert.Single(RealizesLexicon.Read(path));
        var weighted = Assert.Single(RealizesLexicon.Weighted([candidate], [(Nfc, 7L)]));

        Assert.Equal(Nfc, candidate.Form);
        Assert.Equal("\u010d", candidate.Form[..1]);
        Assert.Equal(7L, weighted.Tokens);
    }
}
