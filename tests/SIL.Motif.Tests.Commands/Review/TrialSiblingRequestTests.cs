using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialSiblingRequestTests
{
    private static OperationEnvelope Operation(string kind, object? after = null) => new(CanonicalId.Mint("op/"), kind,
        after: after is null ? null : JsonDocument.Parse(JsonSerializer.Serialize(after)).RootElement.Clone());

    [Fact]
    public void OnlyMorphFormWritingOperationsContributeNewFormText()
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint("proposal/"), null,
        [
            Operation("lexical/lexEntry/createAlternateForms", new { morphType = "m", ws = "x", text = "-ish" }),
            Operation("lexical/lexEntry/createLexemeForm", new { nested = new { form = "kwa" } }),
            Operation("lexical/lexEntry/setCitationForm", new { text = "cit" }),
            Operation("grammar/moForm/setForm", new { ws = "x", text = "-ni" }),
            Operation("lexical/lexEntry/setInformation", new { text = "not-a-form-name" }),
            Operation("lexical/lexPronunciation/setForm", new { text = "not-a-form" }),
            Operation("lexical/lexEtymology/setForm", new { text = "not-a-form-either" }),
            Operation("grammar/moForm/clearForm", new { ws = "x", text = "not-written" }),
            Operation("lexical/lexEntry/deleteAlternateForm", new { text = "not-written" }),
            Operation("analysis/langProject/createWordforms", new { ws = "x", text = "word" }),
        ]);

        Assert.Equal(["-ish", "kwa", "cit", "-ni"], TrialSiblingResolver.NewForms(proposal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void SiblingsWithNoFileAndAMissingProjectAreRefusedAsAMissingProject(string? path)
    {
        var request = new EnqueueTrialRequest("missing.fwdata", "1.0", "proposal/one", Words: ["a"])
            { Siblings = new TrialSiblingsRequest(path, 5) };

        var refused = TrialWorkflow.Enqueue(request, Path.Combine(Path.GetTempPath(), "motif-siblings-none"), null,
            BaselineMode.BestEffort, CancellationToken.None);

        Assert.Equal("project.not-found", refused.Refusal!.Code);
    }

    [Theory]
    [InlineData("types.tsv", 0, "--siblings-max")]
    public void SiblingsNeedACorpusTypesFileAndAPositiveCap(string? path, int max, string expected)
    {
        var request = new EnqueueTrialRequest("missing.fwdata", "1.0", "proposal/one", Words: ["a"])
            { Siblings = new TrialSiblingsRequest(path, max) };

        var refused = TrialWorkflow.Enqueue(request, Path.Combine(Path.GetTempPath(), "motif-siblings-none"), null,
            BaselineMode.BestEffort, CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialSiblingsInvalid, refused.Refusal!.Code);
        Assert.Contains(expected, refused.Refusal.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SiblingsNeedAWordListToAddTo(bool allWords)
    {
        var request = new EnqueueTrialRequest("missing.fwdata", "1.0", "proposal/one", AllWords: allWords)
            { Siblings = new TrialSiblingsRequest("types.tsv") };

        var refused = TrialWorkflow.Enqueue(request, Path.Combine(Path.GetTempPath(), "motif-siblings-none"), null,
            BaselineMode.BestEffort, CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialSiblingsInvalid, refused.Refusal!.Code);
        Assert.Contains("--words", refused.Refusal.Message);
    }
}
