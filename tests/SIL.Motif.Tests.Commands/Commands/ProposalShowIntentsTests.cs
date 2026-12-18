using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProposalShowIntentsTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;

    private const string Batch = """
        {"intents":[
          {"verb":"compose-author-phoneme","as":"ph","intent":{"name":"zz","representations":["ʒʒ"]},
           "citation":{"source":"Grammar 2026","locator":"§ 3"}},
          {"verb":"compose-author-natural-class","intent":{"name":"back","abbreviation":"B","members":["@ph:phonemes"]}}
        ]}
        """;

    private string ComposeAndFinalize(string path, string draft, string batch)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, draft, draft), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, draft, batch), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, draft, draft, "Two verbs made these.");
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    private static string Apply(string path, string id)
    {
        Assert.True(DryRunJobRunner.Run(path, Version, id).Succeeded);
        var applied = ProposalCommands.Apply(new ApplyRequest(path, Version, id, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        return applied.Value!.EffectDigest;
    }

    [Fact]
    public void AnAppliedProposalsExportedIntentsReplayOnTheBackupToTheSameEffectDigest()
    {
        var original = pristine.CopyProjectFile();
        var backup = pristine.CopyProjectFile();
        var id = ComposeAndFinalize(original, "first", Batch);
        var firstDigest = Apply(original, id);
        var file = Path.Combine(Path.GetDirectoryName(original)!, "intents.json");

        var shown = ProposalCommands.Show(new ShowProposalRequest(original, Version, id, Select: "intents", OutPath: file), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var receipt = shown.Value!.Out!;
        Assert.Equal((file, "json", 2), (receipt.Path, receipt.Format, receipt.Rows));
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))), receipt.Sha256);
        Assert.Equal(id, shown.Value.ProposalId);
        Assert.Empty(shown.Value.Operations);
        var replayed = ProposalCommands.New(new NewDraftRequest(backup, Version, "replay", "replay"), TestActors.Person);
        Assert.True(replayed.Succeeded);
        var batch = ProposalCommands.ComposeBatch(new ComposeBatchRequest(backup, Version, "replay", File.ReadAllText(file)), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        DraftRationale.Author(backup, "replay", "replay", "Replayed from the first Proposal's intents.");
        var replayId = ProposalCommands.Finalize(new FinalizeRequest(backup, Version, "replay")).Value!.ProposalId;

        Assert.Equal(firstDigest, Apply(backup, replayId));
    }

    [Fact]
    public void TheIntentsFileKeepsEachIntentsLabelAndCitation()
    {
        var path = pristine.CopyProjectFile();
        var id = ComposeAndFinalize(path, "labelled", Batch);

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Select: "intents"), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Null(shown.Value!.Out);
        var intents = shown.Value.Intents!.Value.GetProperty("intents");
        Assert.Equal(2, intents.GetArrayLength());
        Assert.Equal(("compose-author-phoneme", "ph"), (intents[0].GetProperty("verb").GetString(), intents[0].GetProperty("as").GetString()));
        Assert.Equal("Grammar 2026", intents[0].GetProperty("citation").GetProperty("source").GetString());
        Assert.Equal("§ 3", intents[0].GetProperty("citation").GetProperty("locator").GetString());
        Assert.Equal("@ph:phonemes", intents[1].GetProperty("intent").GetProperty("members")[0].GetString());
    }

    [Fact]
    public void IntentsPastTheReplyBudgetAreRefusedAndPointAtOut()
    {
        var path = pristine.CopyProjectFile();
        var entries = string.Join(",", Enumerable.Range(0, 100).Select(index =>
        {
            var form = $"{(char)('a' + index % 26)}{(char)('a' + index / 26)}x";
            return "{\"verb\":\"compose-author-phoneme\",\"intent\":{\"name\":\"phoneme number " + index +
                " with a long name to take room\",\"representations\":[\"" + form + "\"]}}";
        }));
        var id = ComposeAndFinalize(path, "big", "{\"intents\":[" + entries + "]}");

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Select: "intents"), TestActors.Person);

        Assert.False(shown.Succeeded);
        Assert.Equal(RefusalCodes.ProposalIntentsOverBudget, shown.Refusal!.Code);
        Assert.Contains("--out", shown.Refusal.Message);
        var file = Path.Combine(Path.GetDirectoryName(path)!, "big.json");
        Assert.Equal(100, ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Select: "intents", OutPath: file), TestActors.Person).Value!.Out!.Rows);
    }

    [Fact]
    public void AnExistingOutFileIsKeptUnlessForced()
    {
        var path = pristine.CopyProjectFile();
        var id = ComposeAndFinalize(path, "keep", Batch);
        var file = Path.Combine(Path.GetDirectoryName(path)!, "keep.json");
        File.WriteAllText(file, "mine");

        var refused = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Select: "intents", OutPath: file), TestActors.Person);

        Assert.Equal(RefusalCodes.ProposalIntentsOutUnwritable, refused.Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(file));
        Assert.True(ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Select: "intents", OutPath: file, Force: true), TestActors.Person).Succeeded);
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(2, document.RootElement.GetProperty("intents").GetArrayLength());
    }

    [Theory]
    [InlineData("rows", null, false)]
    [InlineData("intents", null, true)]
    public void ASelectThatCannotBeHonouredIsRefused(string? select, string? outPath, bool withCurrent)
    {
        var path = pristine.CopyProjectFile();

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, "any", withCurrent, null, select, outPath), TestActors.Person);

        Assert.Equal(RefusalCodes.ProposalSelectInvalid, shown.Refusal!.Code);
    }

    [Fact]
    public void AProposalOfOtherChangesHasNoIntentsToExport()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, "gloss", "gloss"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, Version, "gloss",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", "other"), TestActors.Person).Succeeded);

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, "gloss", Select: "intents"), TestActors.Person);

        Assert.Equal(RefusalCodes.ProposalIntentsUnreplayable, shown.Refusal!.Code);
    }

    [Fact]
    public void ASingleBatchProposalReplaysExactlyAndASeveralCallOneSaysIdsMayDiffer()
    {
        var path = pristine.CopyProjectFile();
        var id = ComposeAndFinalize(path, "one", Batch);
        var exact = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Select: "intents"), TestActors.Person).Value!;
        Assert.Equal(("exact", null), (exact.Replay, exact.ReplayReason));

        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, "two", "two"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, "two",
            """{"intents":[{"verb":"compose-author-phoneme","intent":{"name":"a","representations":["ʒa"]}}]}"""), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, "two",
            """{"intents":[{"verb":"compose-author-phoneme","intent":{"name":"b","representations":["ʒb"]}}]}"""), TestActors.Person).Succeeded);
        var inexact = ProposalCommands.Show(new ShowProposalRequest(path, Version, "two", Select: "intents"), TestActors.Person);

        Assert.True(inexact.Succeeded, inexact.Refusal?.Message);
        Assert.Equal("ids-may-differ", inexact.Value!.Replay);
        Assert.Contains("several compose calls", inexact.Value.ReplayReason);
    }
}
