using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli;

/// <summary>Two templates of one category become one: the Trial says when Apply will refuse, and retiring the emptied one clears it.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
[Trait("MotifTestLevel", "System")]
public sealed class AffixTemplateMergeRealParserTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    private const string ProductVersion = "0.1.0";

    [RealParserFact]
    public async Task AnEmptiedTemplateStopsApplyUntilItIsRetiredInTheSameDraft()
    {
        var root = MachineScope.UniqueScratch("motif-template-merge-");
        var workerRoot = Path.Combine(root, "worker");
        Directory.CreateDirectory(workerRoot);
        var runner = new JobRunnerLaunchOptions(workerRoot, PanGlossExecutable.TryLocate()!)
        {
            WorkerExecutable = BuildOutput.Worker,
            OwnerNamespace = "motif-template-merge-" + Guid.NewGuid().ToString("N"),
            IdleTimeout = TimeSpan.FromSeconds(1),
        };
        string path;
        CanonicalId emptied, kept, past, plural;
        using (var cache = pristine.NewScratch())
        {
            path = cache.ProjectId.Path;
            RealParserProject.PrepareForParsing(cache, "t", "u", "b", "a", "n", "i");
            var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            var verb = Created(Apply(cache, AuthorPartOfSpeechComposer.Build(cache,
                new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
            past = Slot(cache, verb, "PAST", ws);
            plural = Slot(cache, verb, "PL", ws);
            emptied = Template(cache, verb, "PastOnly", ws, past);
            kept = Template(cache, verb, "Plural", ws, plural);
            Entry(cache, "tub", MoMorphTypeTags.kguidMorphStem, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, verb), vern, ws);
            Entry(cache, "ta", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [past]), vern, ws);
            Entry(cache, "ni", MoMorphTypeTags.kguidMorphSuffix, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, verb, Slots: [plural]), vern, ws);
            new FwDataProjectLoader().SavePrivate(cache);
        }

        try
        {
            var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
            Directory.CreateDirectory(corpora);
            File.WriteAllLines(Path.Combine(corpora, "trial-words.txt"), ["tubta", "tubni", "tubtani"]);
            await SucceedsAsync(runner, drain: false, "source", "add", "--project", path, "words", "--name", "Trial words",
                "--kind", "word-list", "--path", "trial-words.txt", "--apply");
            await SucceedsAsync(runner, drain: false, "baseline", "capture", "--project", path);

            var merge = new (string Verb, object Intent)[]
            {
                ("compose-edit-affix-template", Edit(kept, [plural], [past, plural])),
                ("compose-edit-affix-template", Edit(emptied, [past], [])),
            };
            var (unretired, exit, refused) = await TrialOf(runner, path, "merge-unretired", merge);
            Assert.Equal(2, exit);
            Assert.Contains("Gate: dropped-grammar", refused, StringComparison.Ordinal);
            Assert.Contains("apply.dropped-grammar", refused, StringComparison.Ordinal);
            Assert.Contains("grammar.template.no-slots", refused, StringComparison.Ordinal);
            Assert.Contains("PastOnly", refused, StringComparison.Ordinal);
            Assert.Contains("compose-retire-affix-template", refused, StringComparison.Ordinal);
            var blocked = await RunAsync(runner, drain: false, "apply", "--proposal", unretired, "--project", path, "--json");
            Assert.NotEqual(0, blocked.ExitCode);
            Assert.Contains("apply.dropped-grammar", blocked.Output + blocked.Error, StringComparison.Ordinal);

            var (retired, passed, clean) = await TrialOf(runner, path, "merge-retired",
                [.. merge, ("compose-retire-affix-template", new { template = emptied.Value })], asBatch: true);
            Assert.Equal(0, passed);
            Assert.DoesNotContain("apply.dropped-grammar", clean, StringComparison.Ordinal);
            await SucceedsAsync(runner, drain: true, "apply", "--proposal", retired, "--project", path);

            using var reopened = new FwDataProjectLoader().LoadCache(path);
            var objects = reopened.ServiceLocator.GetInstance<ICmObjectRepository>();
            Assert.False(objects.IsValidObjectId(emptied.ToGuid()));
            var template = (IMoInflAffixTemplate)objects.GetObject(kept.ToGuid());
            Assert.Equal([past.ToGuid(), plural.ToGuid()], template.SuffixSlotsRS.Select(slot => slot.Guid));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Returns the Proposal id, the waited Trial's exit code and what it and a later read of it printed.
    private async Task<(string Proposal, int TrialExit, string Said)> TrialOf(JobRunnerLaunchOptions runner, string path,
        string draft, IReadOnlyList<(string Verb, object Intent)> steps, bool asBatch = false)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, ProductVersion, draft, "Merge two templates"), TestActors.Person).Succeeded);
        if (asBatch)
        {
            var intents = Path.Combine(Path.GetDirectoryName(path)!, draft + ".json");
            File.WriteAllText(intents, JsonSerializer.Serialize(
                new { intents = steps.Select(step => new { verb = step.Verb, intent = step.Intent }) }));
            await SucceedsAsync(runner, drain: false, "compose-batch", "--project", path, "--draft", draft, "--intents", intents);
        }
        else
            foreach (var (verb, intent) in steps)
                await SucceedsAsync(runner, drain: false, verb, "--project", path, "--draft", draft, "--intent", JsonSerializer.Serialize(intent));
        Assert.True(ProposalCommands.Label(new LabelRequest(path, ProductVersion, draft, "Merge two templates")).Succeeded);
        Assert.True(DraftRationale.Write(path, ProductVersion, draft, "The two patterns are one.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposal = finalized.Value!.ProposalId;
        var waited = await RunAsync(runner, drain: true, "trial", "--project", path, proposal, "--wait-timeout-ms", "180000");
        var read = await RunAsync(runner, drain: false, "proposal", "trial", proposal, "--project", path, "--json");
        output.WriteLine($"== trial: exit {waited.ExitCode}\n{waited.Output}\n{waited.Error}\n== read: exit {read.ExitCode}\n{read.Output}\n{read.Error}");
        Assert.Equal(read.Output.Contains("apply.dropped-grammar", StringComparison.Ordinal),
            waited.Output.Contains("apply.dropped-grammar", StringComparison.Ordinal));
        var dropped = JsonAssert.Parse(read.Output)["droppedGrammar"]!;
        Assert.True(dropped["checked"]!.GetValue<bool>());
        Assert.Equal(waited.ExitCode == 0 ? [] : new[] { "grammar.template.no-slots" },
            dropped["introduced"]!.AsArray().Select(finding => finding!["code"]!.GetValue<string>()));
        return (proposal, waited.ExitCode, waited.Output + read.Output);
    }

    private static object Edit(CanonicalId template, CanonicalId[] expected, CanonicalId[] requested) => new
    {
        target = template.Value,
        expectedPrefixSlots = Array.Empty<string>(),
        prefixSlots = Array.Empty<string>(),
        expectedSuffixSlots = expected.Select(id => id.Value).ToArray(),
        suffixSlots = requested.Select(id => id.Value).ToArray(),
    };

    private async Task SucceedsAsync(JobRunnerLaunchOptions runner, bool drain, params string[] arguments)
    {
        var result = await RunAsync(runner, drain, arguments);
        Assert.True(result.ExitCode == 0, string.Join(' ', arguments.Take(2)) + Environment.NewLine + result.Error + Environment.NewLine + result.Output);
    }

    private static Task<(int ExitCode, string Output, string Error)> RunAsync(
        JobRunnerLaunchOptions runner, bool drain, params string[] arguments)
    {
        var start = CliProcess.Start(runner, arguments);
        start.Environment[MotifSettings.DeveloperCommands] = "1";
        if (drain) return CliInProcess.RunDrainingAsync(start);
        var result = CliInProcess.RunStart(start);
        return Task.FromResult((result.ExitCode, result.Output, result.Error));
    }

    private static Proposal Apply(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["lists"] = "1.0", ["lexical"] = "1.0", ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "template-merge", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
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
