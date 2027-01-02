using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli;

/// <summary>A real Trial and Apply of a Proposal over words held in two vernacular writing systems.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
[Trait("MotifTestLevel", "System")]
public sealed class TwoWritingSystemApplyRealParserTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    private const string ProductVersion = "1.0.0";

    // With the second writing system as the default it sorts first, and only it holds the lost word.
    [RealParserTheory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ALossInOneWritingSystemStopsApplyWhenTheOtherIsClean(bool lossSortsFirst, bool earlierLargerRun)
    {
        var root = MachineScope.UniqueScratch("motif-two-ws-apply-");
        var workerRoot = Path.Combine(root, "worker");
        Directory.CreateDirectory(workerRoot);
        var runner = new JobRunnerLaunchOptions(workerRoot, PanGlossExecutable.TryLocate()!)
        {
            WorkerExecutable = BuildOutput.Worker,
            OwnerNamespace = "two-ws-" + Guid.NewGuid().ToString("N")[..8],
            IdleTimeout = TimeSpan.FromMilliseconds(500),
        };
        string path;
        CanonicalId template, past, plural;
        using (var cache = pristine.NewScratch())
        {
            path = cache.ProjectId.Path;
            if (lossSortsFirst)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var vernacular = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems;
                    var earlier = cache.ServiceLocator.WritingSystemManager.Get(NewLangProjFixture.SecondVernacularTag);
                    vernacular.Remove(earlier);
                    vernacular.Insert(0, earlier);
                });
            RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "i");
            var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            var verb = Created(Apply(cache, AuthorPartOfSpeechComposer.Build(cache,
                new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
            past = Slot(cache, verb, "PAST", ws);
            plural = Slot(cache, verb, "PL", ws);
            Template(cache, verb, "PastOnly", ws, past);
            template = Template(cache, verb, "Plural", ws, plural);
            Entry(cache, "tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb), vern, ws);
            Entry(cache, "ta", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [past]), vern, ws);
            Entry(cache, "ni", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [plural]), vern, ws);
            var first = cache.DefaultVernWs;
            var second = cache.WritingSystemFactory.GetWsFromStr(lossSortsFirst
                ? NewLangProjFixture.VernacularTag : NewLangProjFixture.SecondVernacularTag);
            // The second writing system holds only the word the Proposal keeps.
            Approved(cache, "tubta", "ta", [first, second]);
            Approved(cache, "tubni", "ni", [first]);
            new FwDataProjectLoader().SavePrivate(cache);
        }

        try
        {
            var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
            Directory.CreateDirectory(corpora);
            File.WriteAllLines(Path.Combine(corpora, "trial-words.txt"), ["tubta", "tubni"]);
            await Succeeds(runner, "source", "add", "--project", path, "words", "--name", "Trial words",
                "--kind", "word-list", "--path", "trial-words.txt", "--apply");
            await Succeeds(runner, "baseline", "capture", "--project", path);

            if (earlierLargerRun)
            {
                var larger = Path.Combine(corpora, "larger-words.txt");
                File.WriteAllLines(larger, ["tubta", "tubni", "tub"]);
                await Succeeds(runner, "assess", path, "--words", larger);
            }

            const string draft = "drop-plural";
            Assert.True(ProposalCommands.New(new NewDraftRequest(path, ProductVersion, draft, "Plural takes past"), TestActors.Person).Succeeded);
            await Succeeds(runner, "compose-edit-affix-template", "--project", path, "--draft", draft, "--intent",
                JsonSerializer.Serialize(new
                {
                    target = template.Value,
                    expectedPrefixSlots = Array.Empty<string>(),
                    prefixSlots = Array.Empty<string>(),
                    expectedSuffixSlots = new[] { plural.Value },
                    suffixSlots = new[] { past.Value },
                }));
            Assert.True(ProposalCommands.Label(new LabelRequest(path, ProductVersion, draft, "Plural takes past")).Succeeded);
            Assert.True(DraftRationale.Write(path, ProductVersion, draft, "Probe a loss.").Succeeded);
            var finalized = DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion, draft));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var proposal = finalized.Value!.ProposalId;
            await Succeeds(runner, "dry-run", "--project", path, proposal);
            // The Trial exits non-zero for the loss; its records are what Apply judges.
            var trial = await RunAsync(runner, "trial", "--project", path, proposal, "--wait-timeout-ms", "180000");
            output.WriteLine($"== trial: exit {trial.ExitCode}\n{trial.Output}\n{trial.Error}");

            using (var database = ProjectMotifDatabase.Open(path))
            {
                var assessments = new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(proposal));
                var correctnessCount = assessments.Count(record => record.Kind == RegressionChecker.RequiredKind);
                if (correctnessCount != 2)
                {
                    var jobs = new JobRepository(database)
                        .ListByProjectAndKind(ProjectWorkspaceKey.Compute(database.Project), JobCommands.TrialKind);
                    var assessmentSummary = assessments.Count == 0
                        ? "(none)"
                        : string.Join(", ", assessments.Select(record => $"{record.AssessmentId}:{record.Kind}"));
                    var jobSummary = jobs.Count == 0
                        ? "(none)"
                        : string.Join("; ", jobs.Select(job =>
                            $"{job.JobId}:{job.Status}:{job.FailureCategory}:{job.ResultJson ?? "(null)"}"));
                    Assert.Fail(
                        $"Expected 2 {RegressionChecker.RequiredKind} assessments for {proposal}, found {correctnessCount}.{Environment.NewLine}" +
                        $"trial exit={trial.ExitCode}{Environment.NewLine}" +
                        $"trial stderr:{Environment.NewLine}{trial.Error}{Environment.NewLine}" +
                        $"trial stdout:{Environment.NewLine}{trial.Output}{Environment.NewLine}" +
                        $"assessments: {assessmentSummary}{Environment.NewLine}" +
                        $"trial jobs: {jobSummary}");
                }
            }

            var person = await RunAsync(runner, "apply", "--proposal", proposal, "--project", path, "--json");
            Assert.NotEqual(0, person.ExitCode);
            Assert.Contains("apply.regression", person.Output + person.Error, StringComparison.Ordinal);
            Assert.Contains("in writing system " + (lossSortsFirst ? "es" : "fr"), person.Output + person.Error,
                StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Approved(LcmCache cache, string form, string suffix, int[] writingSystems)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(form, writingSystems[0]));
            foreach (var other in writingSystems.Skip(1))
                wordform.Form.set_String(other, TsStringUtils.MakeString(form, other));
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            foreach (var morph in new[] { "tub", suffix })
            {
                var entry = services.GetInstance<ILexEntryRepository>().AllInstances()
                    .Single(item => item.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text == morph);
                var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = entry.LexemeFormOA;
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
            }
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
        });
    }

    private static async Task Succeeds(JobRunnerLaunchOptions runner, params string[] arguments)
    {
        var result = await RunAsync(runner, arguments);
        Assert.True(result.ExitCode == 0, string.Join(' ', arguments.Take(2)) + Environment.NewLine + result.Error + Environment.NewLine + result.Output);
    }

    private static Task<(int ExitCode, string Output, string Error)> RunAsync(
        JobRunnerLaunchOptions runner, params string[] arguments)
    {
        var start = CliProcess.Start(runner, arguments);
        start.Environment[MotifSettings.DeveloperCommands] = "1";
        return CliInProcess.RunDrainingAsync(start);
    }

    private static Proposal Apply(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "two-ws", "", ApplyModes.Person);
        return proposal;
    }

    private static CanonicalId Created(Proposal proposal, string kind) =>
        Assert.Single(proposal.Operations, operation => operation.Kind == kind).EntityId!.Value;

    private static CanonicalId Slot(LcmCache cache, CanonicalId verb, string name, string ws) =>
        Created(Apply(cache, AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, name, ws, true))),
            PartOfSpeechAffixSlotsOperationKinds.Create);

    private static CanonicalId Template(LcmCache cache, CanonicalId verb, string name, string ws, CanonicalId slot) =>
        Created(Apply(cache, AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, name, ws, [], [slot], true))), PartOfSpeechAffixTemplatesOperationKinds.Create);

    private static void Entry(LcmCache cache, string form, Guid morphType, LexicalEntryMsa msa, string vern, string anal) =>
        Apply(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form, vern,
            CanonicalId.FromGuid(morphType), form, anal, msa)));
}
