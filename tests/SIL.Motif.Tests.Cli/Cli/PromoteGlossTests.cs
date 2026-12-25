using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using System;
using System.IO;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands.Catalog;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// <c>promote-gloss</c> — the only sanctioned route from the Motif store into the language project
/// (ADR 0023 decision 1): a <c>lexical/lexSense/setGloss</c> operation whose value is
/// evidenced by a stored corpus, carrying that corpus's origin forward as non-hashed provenance so a
/// licence obligation (e.g. CC-BY-SA attribution) is never lost between the evidence and the entry it
/// justified.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class PromoteGlossTests : IDisposable
{
    private const string ProductVersion = "1.0";

    private readonly string _root =
        MachineScope.Scratch("motif-promote-gloss-tests", Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot;
    private readonly string _fwDataPath;
    private readonly string _senseTarget;
    private readonly string _entryTarget;

    public PromoteGlossTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
        _senseTarget = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        _entryTarget = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        SeededGdrs.Seed(scratch);
        new FwDataProjectLoader().SavePrivate(scratch);
    }

    private CommandOutcome<CorpusAddedResponse> AddCorpus(
        string fwDataPath, string productVersion, string corpusId, string description, string? uri,
        string? licence, LicenceCapabilities capabilities, string tokeniser, string tokeniserVersion,
        string? tokeniserNotes) =>
        CorpusCommands.AddCorpus(new AddCorpusRequest(
            fwDataPath, productVersion, corpusId, description, uri, licence, capabilities, tokeniser,
            tokeniserVersion, tokeniserNotes));

    private CommandOutcome<DraftCreatedResponse> NewDraft(
        string fwDataPath, string productVersion, string draftName, string? label) =>
        ProposalCommands.New(new NewDraftRequest(fwDataPath, productVersion, draftName, label), TestActors.Person);

    private CommandOutcome<PromoteGlossAddedResponse> PromoteGloss(
        string fwDataPath, string productVersion, string draftName, string target, string ws, string text,
        string corpusId, string? documentId = null) =>
        ProposalCommands.PromoteGloss(new PromoteGlossRequest(
            fwDataPath, productVersion, draftName, target, ws, text, corpusId, documentId), TestActors.Person);

    private CommandOutcome<ProposalFinalizedResponse> FinalizeDraft(
        string fwDataPath, string productVersion, string draftName) =>
        DraftRationale.Finalize(new FinalizeRequest(fwDataPath, productVersion, draftName));

    private CommandOutcome<ProposalDetailProjection> ShowProposal(
        string fwDataPath, string productVersion, string proposalId) =>
        ProposalCommands.Show(new ShowProposalRequest(fwDataPath, productVersion, proposalId), TestActors.Person);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void PromoteGlossCliCitationKeepsTheCorpusOriginBesideIt()
    {
        SeedCorpus();
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "cited", null).Succeeded);

        var start = CliProcess.CreateStartInfo(_workerRoot, null, developerCommands: true);
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
        var result = CliInProcess.Run(start,
            "promote-gloss", "--project", _fwDataPath, "--draft", "cited", "--target", _senseTarget,
            "--ws", "en", "--text", "a cited gloss", "--guide", "GDR-1", "--corpus", "wiki-testlang", "--cite-source",
            "Grammar 2026", "--cite-locator", "§ 6", "--json");

        Assert.Equal(0, result.ExitCode);
        var draft = JsonSerializer.Deserialize<SIL.Motif.Commands.Store.DraftDocument>(ReadDraftJson("cited"),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var operation = Assert.Single(draft.Operations);
        var citation = OperationCitation.FromProvenance(operation.Provenance);
        Assert.Equal(new CitationView("Grammar 2026", "§ 6"), new CitationView(citation!.Source, citation.Locator));
        Assert.Equal("wiki-testlang", Assert.Single(draft.PromotionProvenance).GetProperty("corpusId").GetString());
    }

    private void SeedCorpus(string corpusId = "wiki-testlang", string? licence = "CC-BY-SA-4.0") =>
        Assert.True(
            AddCorpus(
                _fwDataPath, ProductVersion, corpusId, "Testlang Wikipedia dump",
                uri: "https://example.invalid/dump", licence: licence, capabilities: LicenceCapabilities.Unknown(),
                tokeniser: "whitespace-and-punctuation", tokeniserVersion: "1", tokeniserNotes: null).Succeeded);

    [Fact]
    public void PromoteGlossOnASlotAnEarlierGlossAlreadyWritesIsRefusedWhenAdded()
    {
        SeedCorpus();
        var target = _senseTarget;
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "slot", null).Succeeded);
        var typed = ProposalCommands.AddSetGloss(new AddSetGlossRequest(
            _fwDataPath, ProductVersion, "slot", target, "en", "typed"), TestActors.Person);
        Assert.True(typed.Succeeded);
        var before = ReadDraftJson("slot");

        var promoted = PromoteGloss(_fwDataPath, ProductVersion, "slot", target, "en", "promoted", "wiki-testlang");

        Assert.False(promoted.Succeeded);
        Assert.Equal("draft.invalid", promoted.Refusal!.Code);
        Assert.Contains("same slot", promoted.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(typed.Value!.OperationId, promoted.Refusal.Facts["existingOperationId"]);
        Assert.True(promoted.Refusal.Facts.ContainsKey("duplicateOperationId"));
        Assert.Equal(before, ReadDraftJson("slot"));
    }

    [Fact]
    public void PromoteGloss_AddsTheOperation_AndRecordsTheCorpusOriginAsProvenance()
    {
        SeedCorpus();
        var target = _senseTarget;
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);

        var result = PromoteGloss(
            _fwDataPath, ProductVersion, "d", target, "en", "a promoted gloss", "wiki-testlang");

        Assert.True(result.Succeeded);
        Assert.Equal("wiki-testlang", result.Value!.CorpusId);
        Assert.Equal("CC-BY-SA-4.0", result.Value.Licence);
        DraftRationale.Author(
            _fwDataPath, "d", "Promote a reviewed corpus gloss", "Use the attested corpus analysis in the language project.");

        var finalize = FinalizeDraft(_fwDataPath, ProductVersion, "d");
        Assert.True(finalize.Succeeded);
        var proposalId = finalize.Value!.ProposalId;
        var digest = finalize.Value!.IntentDigest;

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        Assert.Equal(digest, record.IntentDigest);
        var objectJson = record.ProposalJson!;
        var envelope = ProposalJsonParser.Parse(objectJson);
        Assert.NotNull(envelope.Extensions);
        var provenance = Assert.Single(envelope.Extensions!.Value.GetProperty("promotions").EnumerateArray());
        Assert.Equal("wiki-testlang", provenance.GetProperty("corpusId").GetString());
        Assert.Equal("CC-BY-SA-4.0", provenance.GetProperty("licence").GetString());

        // The digest must equal what the SAME operation hashes to with no extensions at all.
        var bareProposal = new Proposal(envelope.ContractVersions, envelope.ProposalId, envelope.Requires, envelope.Operations);
        Assert.Equal(digest, IntentDigest.Compute(bareProposal));
    }

    [Fact]
    public void PromoteGloss_SurfacesInShow_ForAReviewerWhoNeverOpensTheStoreFiles()
    {
        SeedCorpus();
        var target = _senseTarget;
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);
        Assert.True(
            PromoteGloss(_fwDataPath, ProductVersion, "d", target, "en", "a promoted gloss", "wiki-testlang")
                .Succeeded);
        DraftRationale.Author(
            _fwDataPath, "d", "Promote an attested gloss", "Carry the corpus provenance into the finalized proposal.");
        var finalize = FinalizeDraft(_fwDataPath, ProductVersion, "d");
        Assert.True(finalize.Succeeded);
        var proposalId = finalize.Value!.ProposalId;

        var show = ShowProposal(_fwDataPath, ProductVersion, proposalId);
        Assert.True(show.Succeeded);
        using var extensions = JsonDocument.Parse(show.Value!.ExtensionsJson!);
        var promotion = Assert.Single(extensions.RootElement.GetProperty("promotions").EnumerateArray());
        Assert.Equal("wiki-testlang", promotion.GetProperty("corpusId").GetString());
        Assert.Contains("wiki-testlang", ProposalCommandRenderer.Render(show, asJson: true).Output);
    }

    [Fact]
    public void PromoteGloss_UnknownCorpus_Refuses_AndAddsNoOperation()
    {
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);
        var before = ReadDraftJson("d");

        var result = PromoteGloss(
            _fwDataPath, ProductVersion, "d", _senseTarget, "en", "text", "no-such-corpus");

        Assert.False(result.Succeeded);
        Assert.Equal("corpus.not-found", result.Refusal!.Code);
        Assert.Contains("not found", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, ReadDraftJson("d"));
    }

    [Fact]
    public void PromoteGloss_UnknownDocumentWithinAKnownCorpus_Refuses()
    {
        SeedCorpus();

        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);
        var result = PromoteGloss(
            _fwDataPath, ProductVersion, "d", _senseTarget, "en", "text", "wiki-testlang",
            "no-such-document");

        Assert.False(result.Succeeded);
        Assert.Equal("corpus.document-not-found", result.Refusal!.Code);
        Assert.Contains("no document", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PromoteGloss_UnknownTarget_Refuses_AndAddsNoOperation()
    {
        SeedCorpus();
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);
        var before = ReadDraftJson("d");
        var missing = CanonicalId.Mint().Value;

        var result = PromoteGloss(_fwDataPath, ProductVersion, "d", missing, "en", "text", "wiki-testlang");

        Assert.False(result.Succeeded);
        Assert.Equal("operation.invalid-target", result.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, result.Refusal.Reason);
        Assert.Contains(missing, result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, ReadDraftJson("d"));
    }

    [Fact]
    public void PromoteGloss_WrongTargetClass_Refuses_AndAddsNoOperation()
    {
        SeedCorpus();
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);
        var before = ReadDraftJson("d");

        var result = PromoteGloss(_fwDataPath, ProductVersion, "d", _entryTarget, "en", "text", "wiki-testlang");

        Assert.False(result.Succeeded);
        Assert.Equal("operation.invalid-target", result.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, result.Refusal.Reason);
        Assert.Contains("LexEntry", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, ReadDraftJson("d"));
    }

    [Fact]
    public void PromoteGloss_SenseCreatedEarlierInSameDraft_Accepted() =>
        AssertPromoteGlossForDraftCreatedSense(SIL.Motif.Runner.Operations.LexEntrySensesOperationKinds.Create, _entryTarget);

    [Fact]
    public void PromoteGloss_SubsenseCreatedEarlierInSameDraft_Accepted() =>
        AssertPromoteGlossForDraftCreatedSense(SIL.Motif.Runner.Operations.LexSenseSensesOperationKinds.Create, _senseTarget);

    private void AssertPromoteGlossForDraftCreatedSense(string createKind, string ownerTarget)
    {
        SeedCorpus();
        Assert.True(NewDraft(_fwDataPath, ProductVersion, "d", null).Succeeded);
        var createdSenseId = CanonicalId.Mint().Value;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var repository = new ProposalRepository(database);
            var loaded = repository.GetDraft("d").ProposalJson!;
            var draft = ProposalCommands.DeserializeDraft(loaded);
            draft.Operations.Add(new SIL.Motif.Commands.Store.DraftOperation
            {
                OperationId = CanonicalId.Mint().Value,
                Kind = createKind,
                Target = ownerTarget,
                EntityId = createdSenseId,
                After = new Dictionary<string, JsonElement>(),
            });
            Assert.True(repository.TrySaveDraft("d", loaded, ProposalCommands.SerializeDraft(draft)));
        }

        var result = PromoteGloss(_fwDataPath, ProductVersion, "d", createdSenseId, "en", "new sense gloss", "wiki-testlang");

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(createdSenseId, result.Value!.Target);
    }

    private string ReadDraftJson(string draftName)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).GetDraft(draftName).ProposalJson!;
    }
}
