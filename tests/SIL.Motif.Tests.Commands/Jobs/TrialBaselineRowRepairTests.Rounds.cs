using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using System.Text;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

public sealed partial class TrialBaselineRowRepairTests
{
    [Theory]
    [InlineData("auto")]
    [InlineData("all")]
    public async Task EveryLaterTrialsBeforeSideParsesNoWordsAsTheEstimatedTimeLimitMoves(string scope)
    {
        foreach (var form in new[] { "lambda", "sigma" }) AddWordform(form);
        var affectsWords = scope == "auto";
        // Initial, raise, then lower: covers moving the estimated limit in both directions.
        int[] limits = [80_000, 740_000, 290_000];
        // A gloss change marks no word, so the "auto" rounds each delete the lexeme form of an entry of their own.
        var doomed = affectsWords ? AddStemEntries(limits.Length) : [];
        var universe = Universe();
        FakeParser.WriteGrammarDigest(_parser, new string('b', 64));
        var version = MotifProductVersion.CurrentText;
        // The estimate follows the newest run's rate, which on a real machine moves with its load.
        var parsedBefore = new List<string>();
        for (var round = 1; round <= limits.Length; round++)
        {
            // The same two words every round, so each round's Before words are the last round's After words.
            using var screen = AffectedSubject.Source.Set(() => new AllNoSource(universe[1], universe[2]));
            var name = "round-" + round;
            Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, version, name, name), TestActors.Person).Succeeded);
            if (affectsWords)
                Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(_fwDataPath, version, name,
                    CanonicalId.FromGuid(doomed[round - 1]).Value), TestActors.Person).Succeeded);
            else
                Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, version, name,
                    CanonicalId.FromGuid(_seed.FirstSenseId).Value, "en", "gloss " + round), TestActors.Person).Succeeded);
            DraftRationale.Author(_fwDataPath, name, name, "Why " + name + " is right.");
            var finalized = ProposalCommands.Finalize(new FinalizeRequest(_fwDataPath, version, name), TestActors.Person);
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            StoreRateFor(limits[round - 1]);

            // No parser path: the command finds the parser itself.
            var trial = await CliInProcess.RunDrainingAsync(CliProcess.CreateStartInfo(_managedRoot, _parser, false,
                ["trial", "--project", _fwDataPath, finalized.Value!.ProposalId, "--scope", scope]));
            var read = Trials.Read(new ReadTrialRequest(_fwDataPath, finalized.Value!.ProposalId));
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.True(read.Value?.Phases is not null, $"exit {trial.ExitCode}: {trial.Output}{trial.Error}");
            var phase = read.Value!.Phases!.Single(item => item.Name == TrialPhaseNames.ParseBefore);
            parsedBefore.Add($"{round}: {phase.Detail}");

            var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, finalized.Value!.ProposalId, null,
                TestActors.Person), parserPath: _parser);
            Assert.True(applied.Succeeded, applied.Refusal?.Message + trial.Output + trial.Error);
            Assert.True(applied.Value!.Receipt!.BeforeEvidence!.Bound, applied.Value.Receipt.BeforeEvidence.Reason);
        }

        Assert.True(parsedBefore.Skip(1).All(line => line.Contains(" 0 parsed", StringComparison.Ordinal) &&
            !line.Contains(" 0 words reused", StringComparison.Ordinal)), string.Join("\n", parsedBefore));
    }

    private IReadOnlyList<Guid> AddStemEntries(int count)
    {
        var added = new List<Guid>();
        Edit(cache =>
        {
            var services = cache.ServiceLocator;
            var stem = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            for (var index = 0; index < count; index++)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = stem;
                form.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("doomed" + index, cache.DefaultVernWs));
                added.Add(entry.Guid);
            }
        });
        return added;
    }

    private void StoreRateFor(int limitMilliseconds)
    {
        const decimal work = 1_000_000m;
        var typical = ParserWorkLimitEstimator.TypicalMachineRate;
        var atTypical = ParseRunLimits.SafetyNetTime(ParserWorkLimit.Default, typical)!.Value.TotalMilliseconds;
        var probe = work * typical.MillisecondsPerAttempt / ParserWorkLimit.WorkPerAttempt;
        var elapsed = (long)(probe * limitMilliseconds / (decimal)atTypical);
        var stored = ProjectStoreCommand.Run(_fwDataPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ResultLayers SET TimedParserWork = $work, TimedElapsedMs = $elapsed;";
            command.Parameters.AddWithValue("$work", work.ToString(System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$elapsed", elapsed);
            command.ExecuteNonQuery();
            return CommandOutcome<string>.Success("stored");
        });
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
    }
}
