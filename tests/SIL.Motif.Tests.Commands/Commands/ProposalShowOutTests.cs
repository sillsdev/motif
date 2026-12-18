using System.Security.Cryptography;
using System.Text;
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
public sealed class ProposalShowOutTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;

    // Enough phonemes that the operations are well over the 8 KB read budget, so the default read pages.
    private (string Project, string Id) BigProposal()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, Version, "big", "big"), TestActors.Person).Succeeded);
        var intents = string.Join(",", Enumerable.Range(0, 120).Select(index =>
            $$$"""{"verb":"compose-author-phoneme","intent":{"name":"p{{{index}}}","representations":["q{{{index}}}x"]}}"""));
        var composed = ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, "big", "{\"intents\":[" + intents + "]}"), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "big", "big", "Many phonemes.");
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, Version, "big"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return (path, finalized.Value!.ProposalId);
    }

    [Fact]
    public void OutWritesEveryOperationOfAProposalLargerThanOnePageWithAfterJsonIntact()
    {
        var (path, id) = BigProposal();
        var file = Path.Combine(Path.GetDirectoryName(path)!, "ops.json");
        var whole = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person).Value!;
        var page = ReadBudgetFit(path, id);
        Assert.True(page.OperationsTruncated);

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, OutPath: file), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        using var written = JsonDocument.Parse(File.ReadAllText(file));
        var operations = written.RootElement.GetProperty("operations");
        Assert.True(File.ReadAllBytes(file).Length > 8192);
        Assert.Equal(written.RootElement.GetProperty("operationTotal").GetInt32(), operations.GetArrayLength());
        Assert.Equal(whole.Operations.Count, operations.GetArrayLength());
        Assert.False(written.RootElement.TryGetProperty("operationsTruncated", out _));
        Assert.False(written.RootElement.TryGetProperty("nextCursor", out _));
        for (var index = 0; index < operations.GetArrayLength(); index++)
            Assert.Equal(whole.Operations[index].AfterJson, operations[index].GetProperty("afterJson").GetString());
    }

    private static ProposalDetailProjection ReadBudgetFit(string path, string id)
    {
        var detail = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person).Value!;
        return SIL.Motif.Contract.Query.Subjects.ReadBudget.Fit(ResultPaging.HeavyRowLimit, rows => detail.Window(0, rows));
    }

    [Fact]
    public void TheReceiptNamesThePathJsonTheOperationCountAndTheFilesSha256AndTheReplyCarriesNoOperations()
    {
        var (path, id) = BigProposal();
        var file = Path.Combine(Path.GetDirectoryName(path)!, "nested", "ops.json");

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, OutPath: file), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var receipt = shown.Value!.Out!;
        Assert.Equal((file, "json"), (receipt.Path, receipt.Format));
        Assert.Equal(shown.Value!.OperationTotal, receipt.Rows);
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))), receipt.Sha256);
        Assert.Empty(shown.Value.Operations);
        Assert.True(receipt.Rows > 120);
        Assert.Equal(id, shown.Value.ProposalId);
    }

    [Fact]
    public void AnExistingFileIsKeptUnlessForceReplacesIt()
    {
        var (path, id) = BigProposal();
        var file = Path.Combine(Path.GetDirectoryName(path)!, "ops.json");
        File.WriteAllText(file, "keep");

        var refused = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, OutPath: file), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.PagingInvalid, refused.Refusal!.Code);
        Assert.Contains("--force", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(file));
        var forced = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, OutPath: file, Force: true), TestActors.Person);
        Assert.True(forced.Succeeded, forced.Refusal?.Message);
        Assert.NotEqual("keep", File.ReadAllText(file));
    }

    [Fact]
    public void OutWithRecordsOrForceAloneIsRefused()
    {
        var (path, id) = BigProposal();
        var file = Path.Combine(Path.GetDirectoryName(path)!, "ops.json");

        var records = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Records: new ShowRecordGrouping(), OutPath: file), TestActors.Person);
        var force = ProposalCommands.Show(new ShowProposalRequest(path, Version, id, Force: true), TestActors.Person);

        Assert.Equal(RefusalCodes.ProposalSelectInvalid, records.Refusal!.Code);
        Assert.Equal(RefusalCodes.ProposalSelectInvalid, force.Refusal!.Code);
        Assert.False(File.Exists(file));
    }
}
