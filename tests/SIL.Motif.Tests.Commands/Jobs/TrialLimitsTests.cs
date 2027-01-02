using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial stops a word at the same deterministic cap Assess does; time is only a safety net.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class TrialLimitsTests
{
    private const string ProductVersion = "1.0";
    private readonly string _fwDataPath;
    private readonly string _senseTarget;

    public TrialLimitsTests(PristineProjectFixture pristine)
    {
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
        _senseTarget = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
    }

    [Fact]
    public void WholeRunBudgetIsValidatedAndPersistsWithSelectionLimits()
    {
        var limits = new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null, 90);
        SaveDefault(limits);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new NamedSelectionRepository(database);
        var saved = repository.GetDefault()!;
        Assert.Equal(90, saved.Limits.AssessBudgetSeconds);
        repository.SetLimits(saved.Name, saved.Revision.ToString(), limits with { AssessBudgetSeconds = 120 });
        Assert.Equal(120, repository.GetDefault()!.Limits.AssessBudgetSeconds);
        Assert.NotNull((limits with { AssessBudgetSeconds = 0 }).ValidationError());
        Assert.NotNull((limits with { AssessBudgetSeconds = 59 }).ValidationError());
        Assert.Null((limits with { AssessBudgetSeconds = 60 }).ValidationError());
    }

    [Fact]
    public void OmittedBudgetKeepsSavedValueThroughBothSelectionCommands()
    {
        SaveDefault(new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null, 120));
        var current = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(_fwDataPath)).Value!.Selection!;
        var omitted = new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null);
        var changed = SelectionCommands.SetLimits(new SetSelectionLimitsRequest(_fwDataPath,
            current.Name, current.Revision, omitted));
        Assert.True(changed.Succeeded, changed.Refusal?.Message);
        Assert.Equal(120, changed.Value!.Limits.AssessBudgetSeconds);
        var replaced = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_fwDataPath,
            current.Name, [], ["word"], omitted, changed.Value.Revision));
        Assert.True(replaced.Succeeded, replaced.Refusal?.Message);
        Assert.Equal(120, replaced.Value!.Selection!.Limits.AssessBudgetSeconds);
    }

    [Fact]
    public void ATrialHonoursTheDefaultSelectionsParserWorkLimitAndSizesTheTimeLimitAsASafetyNet()
    {
        SaveDefault(new SelectionParsingLimits(new ParserWorkLimit(5000), SelectionTimeLimitMode.Estimated, null));

        var limits = QueuedLimits("selection-cap");

        Assert.Equal(5000, limits.PerWordParserWorkLimit.Work);
        // 20 ms estimated, a 1 s allowance, a 10 s safety net: never the fixed second a Trial once carried.
        Assert.Equal(TimeSpan.FromSeconds(10), limits.PerWordLimit);
        Assert.NotEqual(TimeSpan.FromSeconds(1), limits.PerWordLimit);
    }

    [Fact]
    public void AnExplicitSelectionTimeIsKeptAsTheUserChoseIt()
    {
        SaveDefault(new SelectionParsingLimits(new ParserWorkLimit(5000), SelectionTimeLimitMode.Explicit, 2500));

        var limits = QueuedLimits("selection-explicit");

        Assert.Equal(5000, limits.PerWordParserWorkLimit.Work);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), limits.PerWordLimit);
    }

    [Fact]
    public void AnUnboundedSelectionGivesATrialNoTimeLimitEither()
    {
        SaveDefault(new SelectionParsingLimits(ParserWorkLimit.Unbounded, SelectionTimeLimitMode.Estimated, null));

        var limits = QueuedLimits("selection-unbounded");

        Assert.True(limits.PerWordParserWorkLimit.IsUnbounded);
        Assert.Null(limits.PerWordLimit);
    }

    [Fact]
    public void ATrialWithoutASavedSelectionUsesTheDefaultCapAndANonFixedSafetyNet()
    {
        var limits = QueuedLimits("no-selection");

        Assert.Equal(ParserWorkLimit.DefaultWork, limits.PerWordParserWorkLimit.Work);
        Assert.Equal(TimeSpan.FromSeconds(80), limits.PerWordLimit);
    }

    [Fact]
    public void LimitsCopiedFromAnEarlierAssessmentAreNotReplaced()
    {
        SaveDefault(new SelectionParsingLimits(new ParserWorkLimit(5000), SelectionTimeLimitMode.Estimated, null));
        var earlier = new TrialLimits(TimeSpan.FromMilliseconds(700), new ParserWorkLimit(123));

        var limits = QueuedLimits("copied", earlier);

        Assert.Equal(earlier, limits);
    }

    [Fact]
    public void ASavedSelectionAtTheDefaultLimitFollowsTheProjectWorkLimit()
    {
        SaveDefault(new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null));
        WriteProjectConfig("[parser]\nwork-limit = 50000000\n");

        // The Trial freeze, and the trace and why-lost reads that share the resolver.
        Assert.Equal(50_000_000, QueuedLimits("project-limit").PerWordParserWorkLimit.Work);
        Assert.Equal(new ParserWorkLimit(50_000_000), ProjectWorkLimit.ForProject(_fwDataPath).Limit);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.Equal(new ParserWorkLimit(50_000_000),
            ProjectWorkLimit.Effective(database, ProjectStoreCommand.Locate(_fwDataPath)));
    }

    [Fact]
    public void ASavedSelectionAboveOrBelowTheDefaultBeatsTheProjectWorkLimit()
    {
        SaveDefault(new SelectionParsingLimits(new ParserWorkLimit(5000), SelectionTimeLimitMode.Estimated, null));
        WriteProjectConfig("[parser]\nwork-limit = 50000000\n");

        Assert.Equal(5000, QueuedLimits("selection-beats-project").PerWordParserWorkLimit.Work);
        Assert.Equal(new ParserWorkLimit(5000), ProjectWorkLimit.ForProject(_fwDataPath).Limit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInvalidProjectConfigurationRefusesTheTrialAndTheAssessmentReuseFreeze(bool noParser)
    {
        using var missing = noParser ? FakeParser.Nowhere() : null;
        SaveDefault(new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null));
        WriteProjectConfig("[parser]\nwork-limit = \"lots\"\n");
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "bad-config", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, "bad-config",
            _senseTarget, "en", "a gloss"), TestActors.Person).Succeeded);
        var request = new EnqueueTrialRequest(_fwDataPath, ProductVersion, created.Value!.ProposalId, Words: ["word"]);

        var queued = JobCommands.EnqueueTrial(request);
        var frozen = JobCommands.FreezeTrialLimitsForReuse(request, null);

        Assert.False(queued.Succeeded);
        Assert.Equal("config.invalid", queued.Refusal!.Code);
        Assert.False(frozen.Succeeded);
        Assert.Equal("config.invalid", frozen.Refusal!.Code);
    }

    [Fact]
    public void AGivenTimeLimitIsFrozenInTheQueuedInputAndOutOfRangeIsRefused()
    {
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "time-limit", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, "time-limit",
            _senseTarget, "en", "a gloss"), TestActors.Person).Succeeded);
        var request = new EnqueueTrialRequest(_fwDataPath, ProductVersion, created.Value!.ProposalId, Words: ["word"]);

        var refused = JobCommands.EnqueueTrial(request with { BudgetSeconds = 59 });
        var queued = JobCommands.EnqueueTrial(request with { BudgetSeconds = 7200 });

        Assert.Equal(RefusalCodes.AssessInvalidLimit, refused.Refusal?.Code);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.Equal(7200, TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson).BudgetSeconds);
    }

    private void WriteProjectConfig(string text) => File.WriteAllText(
        Path.Combine(Path.GetDirectoryName(_fwDataPath)!, Path.GetFileNameWithoutExtension(_fwDataPath) + ".motif.toml"), text);

    private void SaveDefault(SelectionParsingLimits limits)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        new NamedSelectionRepository(database).SetDefault("Default", [], ["word"], limits, expectedRevision: null);
    }

    private TrialLimits QueuedLimits(string draftName, TrialLimits? supplied = null)
    {
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draftName, null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, draftName,
            _senseTarget, "en", "a gloss"), TestActors.Person).Succeeded);
        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion,
            created.Value!.ProposalId, Words: ["word"], Limits: supplied));
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson).Limits
            ?? throw new Xunit.Sdk.XunitException("The queued Trial carries no limits.");
    }
}

/// <summary>The one rule that turns a Selection's limits into a run's parser work limit and time safety net.</summary>
public sealed class ParseRunLimitsTests
{
    private static readonly ParserAttemptRate Typical = ParserWorkLimitEstimator.TypicalMachineRate;

    [Fact]
    public void TheSafetyNetIsTenTimesTheEstimatedAllowanceAndTheParserWorkLimitStaysPrimary()
    {
        var limits = ParseRunLimits.Resolve(
            new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), Typical);

        Assert.Equal(ParserWorkLimit.DefaultWork, limits.PerWordParserWorkLimit.Work);
        // 200,000 steps estimate 800 ms, the allowance is 8 s, and the safety net is ten times that.
        Assert.Equal(TimeSpan.FromSeconds(80), limits.PerWordLimit);
    }

    [Fact]
    public void ASlowerComputerLengthensTheSafetyNetButNeverTheParserWorkLimit()
    {
        var slow = new ParserAttemptRate(Typical.MillisecondsPerAttempt * 4, IsTypicalMachine: false);

        var limits = ParseRunLimits.Resolve(
            new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), slow);

        Assert.Equal(ParserWorkLimit.DefaultWork, limits.PerWordParserWorkLimit.Work);
        Assert.Equal(TimeSpan.FromSeconds(320), limits.PerWordLimit);
    }

    [Fact]
    public void AnUnboundedParserWorkLimitHasNoSafetyNet()
    {
        var limits = ParseRunLimits.Resolve(
            new SelectionParsingLimits(ParserWorkLimit.Unbounded, SelectionTimeLimitMode.Estimated, null), Typical);

        Assert.Null(limits.PerWordLimit);
    }

    [Fact]
    public void TheWorkCapIsTheParserWorkLimit()
    {
        var limit = new ParserWorkLimit(20_000_000);
        Assert.Equal("20000000", limit.ToWorkCapArgument());
    }

    [Fact]
    public void AnOldAttemptCountTooLargeToConvertClampsToTheLargestLimit()
    {
        Assert.Equal(new ParserWorkLimit(long.MaxValue), ParserWorkLimit.FromAttempts(long.MaxValue));
        Assert.Equal(new ParserWorkLimit(long.MaxValue), ParserWorkLimit.FromAttempts(92233720368547759));
        Assert.Null(ParserWorkLimit.FromAttempts(0));
    }

    [Fact]
    public void AnOldAttemptCountReadsAsOneHundredTimesItsValue() =>
        Assert.Equal(new ParserWorkLimit(20_000_000), ParserWorkLimit.FromAttempts(200_000));

    [Fact]
    public void AnUnboundedParserWorkLimitSendsAnUnboundedWorkCap() =>
        Assert.Equal("unbounded", ParserWorkLimit.Unbounded.ToWorkCapArgument());

    [Fact]
    public void AWorkedOutLimitBelowTheCeilingIsNotCappedOrReported()
    {
        var estimate = ParserWorkLimitEstimator.Calculate(ParserWorkLimit.Default, Typical)!;
        var (time, detail) = ParseRunLimits.SafetyNetWithDetail(ParserWorkLimit.Default, Typical);

        Assert.False(estimate.CeilingApplied);
        Assert.Null(estimate.UnclampedPerWordTimeLimitMs);
        Assert.Equal(TimeSpan.FromSeconds(80), time);
        Assert.Null(detail);
    }

    [Fact]
    public void ASlowTestParserIsClampedToTheCeilingAndReportedInTrialOutput()
    {
        // 1,000 ms/attempt * 200,000 attempts gives a 20,000,000 s safety net.
        var verySlow = new ParserAttemptRate(1_000m, IsTypicalMachine: false);

        var estimate = ParserWorkLimitEstimator.Calculate(ParserWorkLimit.Default, verySlow)!;
        Assert.True(estimate.CeilingApplied);
        Assert.Equal(ParserWorkLimitEstimator.MaxPerWordTimeLimitMs, estimate.PerWordTimeLimitMs);
        Assert.Equal(2_000_000_000L, estimate.UnclampedPerWordTimeLimitMs);

        var (time, detail) = ParseRunLimits.SafetyNetWithDetail(ParserWorkLimit.Default, verySlow);
        Assert.Equal(ParseRunLimits.SafetyNetCeiling, time);
        Assert.NotNull(detail);
        Assert.Contains("3600 s ceiling", detail);
        Assert.Contains("20000000 s", detail);

        var line = TrialTimes.Line(5, [new SIL.Motif.Contract.Responses.TrialPhase(
            SIL.Motif.Contract.Responses.TrialPhaseNames.ParseBefore, 1) { Detail = detail }], null);
        Assert.Contains("3600 s ceiling", line);
    }

    [Fact]
    public void AnOverflowingRateClampsFiniteWorkToTheCeilingAndReportsIt()
    {
        var extreme = new ParserAttemptRate(decimal.MaxValue / 10m, IsTypicalMachine: false);

        var estimate = ParserWorkLimitEstimator.Calculate(ParserWorkLimit.Default, extreme)!;
        Assert.True(estimate.CeilingApplied);
        Assert.Equal(ParserWorkLimitEstimator.MaxPerWordTimeLimitMs, estimate.PerWordTimeLimitMs);
        Assert.Null(estimate.UnclampedPerWordTimeLimitMs);

        var (time, detail) = ParseRunLimits.SafetyNetWithDetail(ParserWorkLimit.Default, extreme);
        Assert.Equal(ParseRunLimits.SafetyNetCeiling, time);
        Assert.Contains("3600 s ceiling", detail);
    }

    [Fact]
    public void AnExplicitUserLimitAboveTheCeilingStaysAsGiven()
    {
        var twoHoursMs = (int)TimeSpan.FromHours(2).TotalMilliseconds;
        var verySlow = new ParserAttemptRate(1_000m, IsTypicalMachine: false);

        var (limits, detail) = ParseRunLimits.ResolveWithDetail(
            SelectionLimitPolicy.Explicit(ParserWorkLimit.Default, twoHoursMs), verySlow);

        Assert.Equal(TimeSpan.FromHours(2), limits.PerWordLimit);
        Assert.Null(detail);
    }

    [Fact]
    public void ASecondPassOnlyCeilingIsReportedWithoutSwallowingNoSecondPassReason()
    {
        // At 0.02 ms/attempt, 20M work is 400 s (under ceiling) and 200M second pass is 4,000 s (clamped).
        var moderateSlow = new ParserAttemptRate(0.02m, IsTypicalMachine: false);
        var (first, firstDetail) = ParseRunLimits.ResolveWithDetail(
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), moderateSlow);
        Assert.Equal(TimeSpan.FromSeconds(400), first.PerWordLimit);
        Assert.Null(firstDetail);

        var (withSecond, secondDetail) = ParseRunLimits.WithSecondPassAndDetail(first, moderateSlow, null, explicitTime: false);
        Assert.Equal(ParseRunLimits.SafetyNetCeiling, withSecond.SecondPass!.PerWordLimit);
        Assert.NotNull(secondDetail);
        Assert.StartsWith("second pass: worked-out time limit capped at 3600 s ceiling", secondDetail);
        Assert.Contains("4000 s", secondDetail);

        var combined = secondDetail + " No second pass: work limit unchanged.";
        Assert.Equal(secondDetail, ParseRunLimits.ExtractCeilingNote(combined));
    }
}
