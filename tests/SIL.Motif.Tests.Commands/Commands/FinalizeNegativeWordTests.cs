using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Finalize names a new headword that a declared negative word set holds, without refusing.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class FinalizeNegativeWordTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Theory]
    [InlineData("kaka", true)]
    [InlineData("kiki", false)]
    public void ANewHeadwordInADeclaredNegativeSetIsNamed(string headword, bool named)
    {
        string path, vernacular, analysis, category;
        using (var cache = pristine.NewScratch())
        {
            path = cache.ProjectId.Path;
            vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            category = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                .GetObject(pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First()
                .PartOfSpeechRA.Guid).Value;
        }
        var directory = Path.GetDirectoryName(path)!;
        File.WriteAllText(Path.Combine(directory, "never.jsonl"),
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
            "{\"caseId\":\"neg-1\",\"word\":\"kaka\",\"writingSystemId\":\"" + vernacular +
            "\",\"source\":{\"citation\":\"negative list\"},\"expectationRefs\":[]}\n");
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(
                new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path))),
            "[[review-word-set]]\nid = \"bad-forms\"\nname = \"Bad forms\"\nrole = \"negative\"\nmanifest = \"never.jsonl\"\n");
        var morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
        Assert.True(ProposalCommands.New(new(path, Version, "new-word", "Nothing"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "new-word", "compose-author-lexical-entry",
            $$$"""{"form":"{{{headword}}}","formWs":"{{{vernacular}}}","morphType":"{{{morphType}}}","gloss":"thing","analysisWs":"{{{analysis}}}","msa":{"kind":"stem","category":"{{{category}}}"}}"""),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "new-word", "New word", "Adds one stem.");

        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, Version, "new-word"), TestActors.Person);

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var warnings = finalized.Value!.Warnings ?? [];
        if (!named)
        {
            Assert.DoesNotContain(warnings, warning => warning.Contains("negative", StringComparison.Ordinal));
            return;
        }
        var only = Assert.Single(warnings, warning => warning.Contains("negative", StringComparison.Ordinal));
        Assert.Contains("'kaka'", only, StringComparison.Ordinal);
        Assert.Contains("bad-forms", only, StringComparison.Ordinal);
        Assert.Contains("change the Draft, or correct the list", only, StringComparison.Ordinal);
    }
}
