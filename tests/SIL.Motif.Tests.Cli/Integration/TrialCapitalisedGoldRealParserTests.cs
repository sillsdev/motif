using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

/// <summary>A capitalised gold word the real parser cannot read as written is judged through its lowercase form.</summary>
[Trait("MotifTestLevel", "System")]
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class TrialCapitalisedGoldRealParserTests(PristineProjectFixture pristine)
{
    private const string Word = "Tata";

    [RealParserFact]
    public async Task ARetiredHomographHoldsTheCapitalisedGoldWordInCheckAndTrial()
    {
        var path = pristine.CopyProjectFile();
        var workerRoot = MachineScope.UniqueScratch("motif-capital-gold-");
        Directory.CreateDirectory(workerRoot);
        var loader = new FwDataProjectLoader();
        string writingSystem;
        using (var cache = loader.LoadScratchCopy(path))
        {
            writingSystem = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
                foreach (var id in new[] { pristine.Seed.FirstEntryId, pristine.Seed.SecondEntryId })
                    entries.GetObject(id).LexemeFormOA.Form.set_String(cache.DefaultVernWs, "tata");
            });
            // The inventory holds no capital letter.
            RealParserProject.PrepareForParsing(cache, "t", "a");
        }
        var located = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        File.WriteAllText(ProjectConfigurationReader.PathFor(located),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(path)!, "gold.jsonl"),
        [
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
            "{\"caseId\":\"one\",\"word\":\"" + Word + "\",\"writingSystemId\":\"" + writingSystem +
                "\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}",
        ]);
        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);

        const string draft = "capital-gold";
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, version, draft, "Retires a homograph"),
            TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(path, version, draft, "compose-delete-lexical-entry",
            JsonSerializer.Serialize(new { entry = CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value })),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        var check = CheckCommand.Run(new CheckRequest(path, draft, [Word]));

        Assert.True(check.Succeeded, check.Refusal?.Message);
        Assert.Contains("lost a reading", check.Value!.Hold ?? "", StringComparison.Ordinal);

        Assert.True(DraftRationale.Write(path, version, draft, "Retires one of two entries.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        var job = await DraftTrials.RunAsync(path, proposalId, [Word],
            IsolatedRunner.Process(workerRoot, PanGlossExecutable.TryLocate()));

        var read = TrialReviewReads.ReadJobAfterWait(path, version, proposalId, job, TimeSpan.FromMinutes(1));

        Assert.True(read.Succeeded, read.Refusal?.Message);
        var report = Assert.IsType<AvailableTrialResult>(read.Value).Report;
        var held = Assert.Single(report.Gate!.Holds!, hold => hold.Kind == TrialHoldKind.LostGoldReadings);
        Assert.Equal([Word], held.Words);
    }
}
