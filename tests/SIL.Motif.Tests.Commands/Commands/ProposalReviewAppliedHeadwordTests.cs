using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProposalReviewAppliedHeadwordTests(PristineProjectFixture pristine)
{
    [Fact]
    public void AppliedProposalWithCreatedTargets_StillReadsHeadwordPrefix()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var entryId = CanonicalId.FromGuid(entry.Guid).Value;
        var headword = entry.HeadWord.Text;
        cache.Dispose();

        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        using var database = ProjectMotifDatabase.Open(path);
        var create = new DraftOperation
        {
            OperationId = CanonicalId.Mint("operation/").Value,
            Kind = "lexical/lexSense/setGloss",
            EntityId = entryId,
            Target = CanonicalId.Mint("lexDb/").Value,
            After = JsonSerializer.SerializeToElement(new { ws = "en", text = "a" })
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
        var edit = new DraftOperation
        {
            OperationId = CanonicalId.Mint("operation/").Value,
            Kind = "lexical/lexSense/setGloss",
            Target = entryId,
            DependsOn = [create.OperationId],
            After = JsonSerializer.SerializeToElement(new { ws = "en", text = "b" })
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
        var draft = ProposalReviewTests.Draft([create, edit],
            ProposalReviewTests.Provenance("AuthorLexicalEntry", create, edit));
        var proposalJson = ProposalCommands.BuildProposalJson(draft);
        var intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
        var repository = new ProposalRepository(database);
        var proposalId = CanonicalId.Parse(draft.ProposalId);
        repository.CreateDraft("applied-headword", proposalId,
            JsonSerializer.Serialize(draft, ProposalReviewTests.DraftOptions), TestActors.Person.Identity);
        Assert.Equal(DraftFinalizationResult.Finalized,
            repository.Finalize("applied-headword", intentDigest, proposalJson, "Applied headword"));
        repository.SetStatus(proposalId, ManifestStatus.Applied, null);

        var outcome = ProposalReview.Read(database, project, draft.ProposalId, TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var reviewEntry = Assert.IsType<GrammarChangeEntry>(Assert.Single(outcome.Value!.Entries));
        Assert.StartsWith(headword + ": ", reviewEntry.Title, StringComparison.Ordinal);
    }
}
