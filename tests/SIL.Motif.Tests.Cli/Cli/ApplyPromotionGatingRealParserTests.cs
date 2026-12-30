using SIL.Motif.Tests.Parser;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.LcmUtils;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Core.Text;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The autonomous-apply cases that need a real PanGloss; they skip where none is staged. Kept apart from
/// <see cref="ApplyPromotionGatingAndSweepTests"/> so a class never mixes parser and deterministic tests.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ApplyPromotionGatingRealParserTests : ApplyPromotionGatingFixtureBase
{
    public ApplyPromotionGatingRealParserTests(PristineProjectFixture pristine) : base(pristine)
    {
    }

    [RealParserTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAutonomousApplyWithAMessageAndNoForceSucceeds_AndTheLogShowsModeAndMessage(bool expectedLoss)
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("autonomous-ready", "autonomous ready gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, expectedLoss ? "covered-loss" : "green");

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Glossed from the corpus", WriteNote: true)));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var receipt = result.Value!.Receipt!;
        Assert.Equal(("autonomous", "Glossed from the corpus"),
            (receipt.AppliedLogEntry.Mode, receipt.AppliedLogEntry.Message));
        // The Apply takes no declared-set flag: the sets are the ones recorded on the Trial, and it echoes them.
        if (expectedLoss) Assert.Equal(new[] { "alpha", "beta" }, receipt.DeclaredSets!.ExpectedLosses);
        else Assert.Null(receipt.DeclaredSets);
        var entry = Assert.Single(ProposalCommands.Log(new LogRequest(_fwDataPath), TestActors.Person).Value!.Entries);
        Assert.Equal(("autonomous", "Glossed from the corpus"), (entry.Mode, entry.Description));
    }

    [RealParserFact]
    public void OneTrialIsEnoughWhenItsOnlyLossesAreDeclaredIntendedAfterwards_AndTheApplyListsThem()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("declared-after-success", "declared after success gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "loss-signed");
        var attribution = new ApplyAttribution("Wrong forms retired");
        Assert.Equal("apply.trial-gate",
            PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent, attribution)).Refusal!.Code);

        DeclareExpectedLossesAfterTheTrial(proposalId, "beta", "alpha");

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent, attribution));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var appliedReceipt = result.Value!.Receipt!;
        Assert.Equal(new[] { "alpha", "beta" }, appliedReceipt.WaivedLosses);
        var echo = appliedReceipt.DeclaredSets!;
        Assert.Equal(new[] { "alpha", "beta" }, echo.ExpectedLosses);
        Assert.StartsWith("sha256:", echo.Digest, StringComparison.Ordinal);
        var rendered = SIL.Motif.Projection.Rendering.ProjectionTextRenderer.Render(appliedReceipt);
        Assert.Contains("waived losses", rendered, StringComparison.Ordinal);
        Assert.Contains("declared sets used", rendered, StringComparison.Ordinal);
        Assert.Contains(echo.Digest, rendered, StringComparison.Ordinal);
        // The saved Receipt keeps who was waived, from when, and the report that was judged.
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ReceiptJson FROM Receipts WHERE ProposalId=$id;";
        command.Parameters.AddWithValue("$id", proposalId);
        using var receipt = System.Text.Json.JsonDocument.Parse((string)command.ExecuteScalar()!);
        var waiver = receipt.RootElement.GetProperty("TrialGateWaiver");
        Assert.Equal(echo.Digest, waiver.GetProperty("DeclaredSetsDigest").GetString());
        Assert.Equal(echo.ReportDigest, waiver.GetProperty("ReportDigest").GetString());
        Assert.StartsWith("review-report/", waiver.GetProperty("ReportId").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("sha256:", waiver.GetProperty("ReportDigest").GetString(), StringComparison.Ordinal);
        var losses = waiver.GetProperty("Losses").EnumerateArray().ToArray();
        Assert.Equal(new[] { "alpha", "beta" }, losses.Select(loss => loss.GetProperty("Word").GetString()));
        Assert.All(losses, loss =>
        {
            Assert.Equal("after-trial", loss.GetProperty("Source").GetString());
            Assert.False(string.IsNullOrEmpty(loss.GetProperty("DeclaredUtc").GetString()));
        });
    }

    [RealParserFact]
    public void APersonAppliesAMarkAndThenAClearOfAMisspellingWithItsIntendedFormReadBack()
    {
        var wordformGuid = CreateWordform("motifmisspelt");
        WriteGateConfiguration();
        var wordform = CanonicalId.FromGuid(wordformGuid).Value;
        var tag = NewLangProjFixture.VernacularTag;

        var mark = FinalizeAndTrial("person-misspelled", draft => Assert.True(
            ProposalCommands.ComposeEditAnalysisDecision(new(_fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "misspelled", wordform,
                intendedForm = new { form = "motifmisspelled", writingSystem = tag },
                note = "The Bible text spells it this way throughout",
            })), TestActors.Person).Succeeded));
        RecordAssessment(mark, GetRecord(mark).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(mark, "green");
        var marked = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, mark, TestActors.Person,
            Attribution: new ApplyAttribution("Mark the misspelling")));
        Assert.True(marked.Succeeded, marked.Refusal?.Message);
        Assert.Equal("person", marked.Value!.AppliedLogEntry.Mode);
        Assert.Equal(2, SpellingStatusOf(wordformGuid));
        var shown = ProposalCommands.EvidenceShow(new(_fwDataPath, ProductVersion, wordform));
        var row = Assert.Single(shown.Value!.Records);
        Assert.Equal(("misspelled", WfiWordformSpellingStatusOperationKinds.SetSpellingStatus), (row.Tier, row.Kind));
        Assert.Equal("motifmisspelled", row.Detail["intendedForm"]);
        Assert.Equal(tag, row.Detail["intendedFormWritingSystem"]);
        Assert.Equal("The Bible text spells it this way throughout", row.Detail["note"]);

        WriteGateConfiguration();
        var clear = FinalizeAndTrial("person-cleared", draft => Assert.True(
            ProposalCommands.ComposeEditAnalysisDecision(new(_fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "clear-misspelled", wordform, note = "The form is attested in the lexicon",
            })), TestActors.Person).Succeeded));
        RecordAssessment(clear, GetRecord(clear).IntentDigest!, "Correctness", ("alpha", true));
        // The first Apply moved the Baseline, so the second needs a before measurement of the project as it now is.
        RecordAssessment(null, null, "Correctness", ("alpha", true));
        RecordGate(clear, "green");
        var cleared = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, clear, TestActors.Person,
            Attribution: new ApplyAttribution("Clear the misspelling")));
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Equal(0, SpellingStatusOf(wordformGuid));
        var history = ProposalCommands.EvidenceShow(new(_fwDataPath, ProductVersion, wordform)).Value!.Records;
        Assert.Equal(2, history.Count);
        Assert.Contains(history, record => record.Tier == "undecided" &&
            record.Kind == WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus &&
            record.Detail["note"] == "The form is attested in the lexicon");
    }
}
