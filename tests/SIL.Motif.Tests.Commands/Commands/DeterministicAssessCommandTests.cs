using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="AssessCommand"/> over a real, file-backed seeded project, against a fake
/// <see cref="IAssessor"/> and a <see cref="FakeInvoker"/>: a first run capturing a Baseline and
/// recording Assessments, a second run reusing that Baseline, cancellation recording nothing, an empty
/// Selection's refusal, and the reported progress stages.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class DeterministicAssessCommandTests : IDisposable
{
    private static readonly SelectionRequest AllWordforms = new(true, [], [], false, null);

    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRootsParent =
        Path.Combine(Path.GetTempPath(), "SIL.Motif.AssessCommandTests", Guid.NewGuid().ToString("N"));

    public DeterministicAssessCommandTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_managedRootsParent);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRootsParent, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ARepeatedBeforeAssessmentReusesVerifiedEvidence()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "reuse-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);

        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits,
            reuseBefore: true);
        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits,
            reuseBefore: true);

        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        var sourceFolder = Assert.Single(Directory.GetDirectories(Path.Combine(root, "assessment-sources")));
        Assert.True(File.Exists(Path.Combine(sourceFolder, "source.fwdata")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(sourceFolder, "WritingSystemStore"), "*.ldml"));
        var parseId = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;
        Assert.Equal([parseId], second.Value!.AssessmentIds);
        var fresh = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits);
        Assert.True(fresh.Succeeded, fresh.Refusal?.Message);
        var freshId = fresh.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;
        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Equal(SIL.Motif.Host.PanGloss.GrammarExportFormats.FwData,
            repository.Get(parseId).Invocation!.GrammarExportFormat);
        var report = SIL.Motif.Commands.ReportCommands.Produce(new SIL.Motif.Commands.Requests.ProduceReportRequest(
            seeded.FwDataPath, "1.0", parseId, "coverage", null, null));
        Assert.True(report.Succeeded, report.Refusal?.Message);
        Assert.Equal(SIL.Motif.Host.PanGloss.GrammarExportFormats.FwData, report.Value!.GrammarExportFormat);
        Assert.Equal(JsonSerializer.Serialize(repository.Get(parseId).Words!.Select(word => word.Correctness)),
            JsonSerializer.Serialize(repository.Get(freshId).Words!.Select(word => word.Correctness)));
    }

    [Fact]
    public void AGrownWordListFromDeclaredWordsReusesTheSelectionAndParsesOnlyTheDeclaredWord()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "declared-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "e\u0301a", outcome = "complete" } } });
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var grown = SIL.Motif.Commands.TrialDeclaredWords.Merge(["balay"],
            SIL.Motif.Commands.TrialDeclaredWords.Of(["\u00e9a"], null).Select(word => word.Normalize(System.Text.NormalizationForm.FormD))).ToArray();
        Assert.Equal(["balay", "e\u0301a"], grown);
        var second = AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], grown, false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(second.Succeeded, second.Refusal?.Code + ": " + second.Refusal?.Message);
        Assert.Equal(new ParseReuseReport(1, 1, null), second.Value!.ParseReuse);
    }

    [Fact]
    public void TheBeforeReuseKeyCoversWordsLimitsAndParser()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "key-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" }, new { word = "ba", outcome = "complete" } } });
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        string ParseId(AssessRequest asked, string path, TrialLimits asking) => Assert.IsType<AssessCommandResponse>(
            AssessCommand.AssessWithLimits(asked, root, path, null, CancellationToken.None, asking, reuseBefore: true).Value)
            .AssessmentIds.Where(id => OpenRepository(seeded.FwDataPath).Get(id).Kind == AssessmentKind.ParseTime.ToStoredKind()).Single();

        var first = ParseId(request, parser, limits);
        Assert.Equal(first, ParseId(request, parser, limits));
        var otherWords = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay", "ba"], false, null));
        var longerResult = AssessCommand.AssessWithLimits(otherWords, root, parser, null,
            CancellationToken.None, limits, reuseBefore: true);
        Assert.True(longerResult.Succeeded, longerResult.Refusal?.Code + ": " + longerResult.Refusal?.Message);
        var longer = longerResult.Value!;
        Assert.Equal(new ParseReuseReport(1, 1, null), longer.ParseReuse);
        Assert.NotEqual(first, ParseId(request, parser, limits with { PerWordLimit = TimeSpan.FromMilliseconds(500) }));
        Assert.NotEqual(first, ParseId(request, parser, limits with { PerWordParserWorkLimit = ParserWorkLimit.Unbounded }));
        var other = FakeParser.Copy(Path.Combine(_managedRootsParent, "key-parser-other"));
        FakeParser.BehaveBesideExecutable(other, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        File.AppendAllText(other, " ");
        Assert.NotEqual(first, ParseId(request, other, limits));
    }

    [Fact]
    public void AReuseKeepsALongerEarlierSafetyNetAndSaysWhereItCameFrom()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "net-keep");
        var earlier = new TrialLimits(TimeSpan.FromHours(5), ParserWorkLimit.Default);
        Assert.True(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, earlier, reuseBefore: true).Succeeded);

        var adopted = SIL.Motif.Commands.JobCommands.FreezeTrialLimitsForReuse(
            new SIL.Motif.Commands.Requests.EnqueueTrialRequest(seeded.FwDataPath, "1.0", "x") { Limits = null }, parser);

        Assert.True(adopted.Succeeded, adopted.Refusal?.Message);
        Assert.Equal(TimeSpan.FromHours(5), adopted.Value!.Limits?.PerWordLimit);
        Assert.Contains("kept from assessment", adopted.Value.AdoptedNetDetail);
    }

    [Fact]
    public void AShorterEarlierSafetyNetNeverPinsTheLimit()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "net-max");
        Assert.True(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: true).Succeeded);
        var current = new TrialLimits(TimeSpan.FromSeconds(20), ParserWorkLimit.Default);

        var result = AdoptNet(seeded, current, parser);
        Assert.Equal(current, result.Limits);
        Assert.Null(result.Detail);
        var equal = AdoptNet(seeded, current with { PerWordLimit = TimeSpan.FromSeconds(3) }, parser);
        Assert.NotNull(equal.Detail);
    }

    [Theory]
    [InlineData("no-parser")]
    [InlineData("no-time-net")]
    [InlineData("other-parser-bytes")]
    [InlineData("other-work-limit")]
    [InlineData("changed-baseline")]
    [InlineData("other-assessor")]
    public void TheEarlierSafetyNetIsSkippedUnlessTheMeasurementIsTheSame(string skip)
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "net-skip");
        Assert.True(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromHours(5), ParserWorkLimit.Default), reuseBefore: true).Succeeded);
        var asking = new TrialLimits(TimeSpan.FromSeconds(2), ParserWorkLimit.Default);
        var path = parser;
        if (skip == "no-parser") path = null!;
        if (skip == "no-time-net") asking = asking with { PerWordLimit = null };
        if (skip == "other-parser-bytes") File.AppendAllText(parser, "different executable bytes");
        if (skip == "other-work-limit") asking = asking with { PerWordParserWorkLimit = new ParserWorkLimit(100) };
        if (skip == "other-assessor")
        {
            using var connection = OpenDatabase(seeded.FwDataPath).OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Assessments SET Assessor = 'someone-else'";
            command.ExecuteNonQuery();
        }
        var token = CurrentBaselineToken(seeded.FwDataPath);
        if (skip == "changed-baseline") token = new SIL.Motif.Contract.Baselines.BaselineToken(token.ProjectIdentity,
            "sha256:" + new string('a', 64), token.ProjectionVersion, token.CapturedUtc, token.BundleDigest);

        using var database = OpenDatabase(seeded.FwDataPath);
        var result = SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(database, token, asking, path);

        Assert.Equal(asking, result.Limits);
        Assert.Null(result.Detail);
    }

    [Theory]
    [InlineData("timed-out")]
    [InlineData("capped")]
    public void IncompleteBeforeWordsAreNeverReused(string outcome)
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "incomplete-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
    }

    [Fact]
    public void AnApplyBoundBeforeAssessmentBeatsANewerHeaderWithAnotherLimit()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "bound-wins");
        var bound = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(5), ParserWorkLimit.Default), reuseBefore: false);
        var boundId = bound.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;
        var newer = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(2), ParserWorkLimit.Default), reuseBefore: false);
        Assert.NotEqual(boundId, newer.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId);
        using (var database = OpenDatabase(seeded.FwDataPath))
            new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database)
                .Bind(boundId, CurrentBaselineToken(seeded.FwDataPath).SemanticIdentity);

        var adopted = AdoptNet(seeded, new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), parser);
        Assert.Equal(TimeSpan.FromSeconds(5), adopted.Limits.PerWordLimit);
        Assert.Contains("Apply-bound", adopted.Detail);

        var reused = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            adopted.Limits, reuseBefore: true);
        Assert.True(reused.Value!.ReusedEvidence);
        Assert.Contains(boundId, reused.Value.AssessmentIds);
        Assert.Equal(new ParseReuseReport(1, 0, null), reused.Value.ParseReuse);
    }

    [Fact]
    public void WordsThatCompletedUnderASmallerLimitAreReusedUnderALargerOne()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "smaller-limit");
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: true);

        Assert.Equal([id], second.Value!.AssessmentIds);
        Assert.Equal(new ParseReuseReport(1, 0, null), second.Value.ParseReuse);
        Assert.Equal("1 words reused, 0 parsed", second.Value.ParseReuse!.Describe());
    }

    [Fact]
    public void WordsThatCompletedUnderALargerLimitAreNotReusedUnderASmallerOne()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "larger-limit");
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: true);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);

        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        Assert.Equal(0, second.Value.ParseReuse!.ReusedWords);
        Assert.Equal(1, second.Value.ParseReuse.ParsedWords);
        Assert.Contains("per-word time limit", second.Value.ParseReuse.Refusal);
    }

    [Fact]
    public void ATimedOutWordUnderASmallerLimitIsParsedAgainUnderALargerOne()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "timed-out-smaller"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "timed-out" } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: true);

        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        Assert.Equal(1, second.Value.ParseReuse!.ParsedWords);
        Assert.Contains("timed out", second.Value.ParseReuse.Refusal);
    }

    [Fact]
    public void TheWorkComparisonSurvivesASmallerLimitReuse()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "work-compare"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete", parserWork = 100L } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var before = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        var after = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(3), ParserWorkLimit.Default), reuseBefore: false);
        using var selectedDatabase = OpenDatabase(seeded.FwDataPath);
        var repository = new SIL.Motif.Worker.Store.AssessmentRepository(selectedDatabase);
        var beforeRecord = repository.GetSelected(before.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId);
        var afterRecord = repository.GetSelected(after.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId);

        Assert.True(SIL.Motif.Commands.TrialWorkComparison.AreCompatible(beforeRecord, afterRecord, sameBaseline: true));
        Assert.False(SIL.Motif.Commands.TrialWorkComparison.AreCompatible(afterRecord, beforeRecord, sameBaseline: true));
        Assert.NotNull(SIL.Motif.Commands.TrialWorkComparison.Compare(beforeRecord, afterRecord, sameBaseline: true).BaselineWork);
    }

    [Fact]
    public void TheWorkComparisonStaysAtEqualLimitsWhenTheBaselineHasAWorkCappedWord()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "work-capped"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "capped", parserWork = 100L } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var before = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: false);
        var after = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: false);
        using var database = OpenDatabase(seeded.FwDataPath);
        var repository = new SIL.Motif.Worker.Store.AssessmentRepository(database);
        var beforeRecord = repository.GetSelected(before.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId);
        var afterRecord = repository.GetSelected(after.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId);

        Assert.True(SIL.Motif.Commands.TrialWorkComparison.AreCompatible(beforeRecord, afterRecord, sameBaseline: true));
        Assert.True(beforeRecord.Words!.Single().IsIncomplete);
    }

    [Fact]
    public void ABoundBeforeRecordMatchesTheLaterBaselineOnlyThroughItsBinding()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "bound-match");
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        using var selectedDatabase = OpenDatabase(seeded.FwDataPath);
        var record = new SIL.Motif.Worker.Store.AssessmentRepository(selectedDatabase).GetSelected(
            first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId);
        NonUndoableUnitOfWorkHelper.Do(seeded.Cache.ActionHandlerAccessor,
            () => seeded.Cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().Save(seeded.Cache);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);
        AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), reuseBefore: true);
        var later = CurrentBaselineToken(seeded.FwDataPath);
        using var database = OpenDatabase(seeded.FwDataPath);
        var bindings = new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database);
        Assert.False(bindings.MatchesBaseline(record, later));

        bindings.Bind(record.AssessmentId, later.SemanticIdentity);

        Assert.True(bindings.MatchesBaseline(record, later));
    }

    [Fact]
    public void AGrammarChangeRefusesReuseAndSaysSo()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "grammar-change");
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;
        NonUndoableUnitOfWorkHelper.Do(seeded.Cache.ActionHandlerAccessor,
            () => seeded.Cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().Save(seeded.Cache);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);

        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        Assert.Equal(new ParseReuseReport(0, 1, "no earlier before-evidence for this grammar"), second.Value.ParseReuse);
    }

    private static void ParserTakes(string parser, double elapsedMs) =>
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new[] { new { word = "balay", outcome = "complete", elapsedMs, parserWork = 1_000_000L } },
        });

    private static AssessCommandResponse Ok(SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void TwoAssessRunsWithDifferentLatestRatesResolveTheSameTimeLimit()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "rate-stable");
        ParserTakes(parser, 50_000);
        // Each run sizes its net from the run before it; a run after a slow one asks for a long net.
        var typical = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, null));
        ParserTakes(parser, 1);
        var afterSlow = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, null));
        // The latest rate is now fast, which alone would size a short net; the longer one stays.
        var afterFast = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, null));

        Assert.True(afterSlow.PerWordTimeLimitMs > typical.PerWordTimeLimitMs);
        Assert.Equal(afterSlow.PerWordTimeLimitMs, afterFast.PerWordTimeLimitMs);
    }

    [Fact]
    public void AnAssessAfterATrialResolvesTheTrialsLimitSoTheNextTrialReusesItsBeforeParse()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "assess-after-trial");
        ParserTakes(parser, 1);
        var trialLimits = SIL.Motif.Commands.JobCommands.FreezeTrialLimitsForReuse(
            new SIL.Motif.Commands.Requests.EnqueueTrialRequest(seeded.FwDataPath, "1.0", "x") { Limits = null }, parser).Value!.Limits!;
        Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, trialLimits, reuseBefore: true));

        // The latest rate now sizes a shorter net than the Trial used; the assess keeps the Trial's.
        var assessed = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, null));
        Assert.Equal((long)trialLimits.PerWordLimit!.Value.TotalMilliseconds, assessed.PerWordTimeLimitMs);
        Assert.Equal(trialLimits.PerWordParserWorkLimit, assessed.PerWordParserWorkLimit);

        var nextTrial = SIL.Motif.Commands.JobCommands.FreezeTrialLimitsForReuse(
            new SIL.Motif.Commands.Requests.EnqueueTrialRequest(seeded.FwDataPath, "1.0", "x") { Limits = null }, parser).Value!.Limits!;
        var before = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, nextTrial, reuseBefore: true));
        Assert.Equal(new ParseReuseReport(1, 0, null), before.ParseReuse);
    }

    [Fact]
    public void AnExplicitTimeLimitOrWorkLimitOverridesTheResolvedOne()
    {
        using var seeded = NewSeededScratch();
        var (parser, _, root) = NetFixture(seeded, "explicit-wins");
        Ok(AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null)),
            root, parser, null, CancellationToken.None, new TrialLimits(TimeSpan.FromHours(5), ParserWorkLimit.Default)));
        var typed = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null),
            PerWordLimitMs: 7_000, PerWordParserWorkLimit: new ParserWorkLimit(123));

        var assessed = Ok(AssessCommand.AssessWithLimits(typed, root, parser, null, CancellationToken.None, null));

        Assert.Equal(7_000, assessed.PerWordTimeLimitMs);
        Assert.Equal(new ParserWorkLimit(123), assessed.PerWordParserWorkLimit);
    }

    [Fact]
    public void TheAssessJsonCarriesTheResolvedLimits()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "json-limits");
        var assessed = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(9), new ParserWorkLimit(555))));

        var full = SIL.Motif.Commands.Assess.AssessSummary.Full(assessed);
        var page = SIL.Motif.Commands.Assess.AssessSummary.Page(assessed, 0, 10, detailed: false);

        foreach (var node in new[] { full, page })
        {
            Assert.Equal(9_000, node["perWordTimeLimitMs"]!.GetValue<long>());
            Assert.Equal(555, node["perWordParserWorkLimit"]!["work"]!.GetValue<long>());
        }
    }

    [Fact]
    public void AssessWithoutADefaultSelectionRefusesNamingTheVerbAndTheAlternative()
    {
        using var seeded = NewSeededScratch();
        var (parser, _, root) = NetFixture(seeded, "no-default");

        var outcome = AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, null), root, parser, null,
            CancellationToken.None, null);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.default-missing", outcome.Refusal!.Code);
        Assert.Contains("`motif selection set-default`", outcome.Refusal.Message);
        Assert.Contains("--all-wordforms", outcome.Refusal.Message);
    }

    [Fact]
    public void TheAssessJsonNamesTheMeasuredPopulation()
    {
        using var seeded = NewSeededScratch();
        var (parser, request, root) = NetFixture(seeded, "json-population");
        var assessed = Ok(AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromSeconds(9), new ParserWorkLimit(555))));

        Assert.Equal(1, assessed.Population!.Count!.Value);
        foreach (var node in new[] { SIL.Motif.Commands.Assess.AssessSummary.Full(assessed),
                     SIL.Motif.Commands.Assess.AssessSummary.Page(assessed, 0, 10, detailed: false) })
        {
            var population = node["population"]!;
            Assert.Equal("pasted words", population["name"]!.GetValue<string>());
            Assert.Equal(1, population["count"]!.GetValue<int>());
            Assert.Contains("pasted-words", population["source"]!.GetValue<string>());
        }
    }

    private (string Parser, string Root, TrialLimits Limits) PartialFixture(string name, params string[] words)
    {
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, name));
        FakeParser.BehaveBesideExecutable(parser, new { words = words.Select(word => new { word, outcome = "complete" }).ToArray() });
        return (parser, NewManagedRoot(), new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default));
    }

    private AssessCommandResponse AssessWords(SeededScratch seeded, string parser, string root, TrialLimits limits, params string[] words)
    {
        var result = AssessCommand.AssessWithLimits(
            new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], words, false, null)),
            root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(result.Succeeded, JsonSerializer.Serialize(result.Refusal));
        return result.Value!;
    }

    private static string[] ParsedWordsOf(SeededScratch seeded, AssessCommandResponse response, string kind = "ParseTime")
    {
        var repository = OpenRepository(seeded.FwDataPath);
        return response.Measurements.Where(item => item.Kind == kind)
            .SelectMany(item => repository.Get(item.AssessmentId).Words!.Select(word => word.Word)).Order().ToArray();
    }

    [Fact]
    public void ALongerWordListParsesOnlyTheWordsNoEarlierRunHolds()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-grow", "balay", "ba", "tao");
        var first = AssessWords(seeded, parser, root, limits, "balay", "ba");

        var second = AssessWords(seeded, parser, root, limits, "ba", "balay", "tao");

        Assert.False(second.ReusedEvidence);
        Assert.Equal(new ParseReuseReport(2, 1, null), second.ParseReuse);
        Assert.Equal(["tao"], ParsedWordsOf(seeded, second));
        var firstParse = first.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;
        Assert.Contains(firstParse, second.AssessmentIds);
    }

    [Fact]
    public void AShorterWordListIsServedWhollyByAnEarlierRun()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-shrink", "balay", "ba");
        var first = AssessWords(seeded, parser, root, limits, "balay", "ba");

        var second = AssessWords(seeded, parser, root, limits, "ba");

        Assert.True(second.ReusedEvidence);
        Assert.Equal(new ParseReuseReport(1, 0, null), second.ParseReuse);
        Assert.Equal(first.AssessmentIds.Order(), second.AssessmentIds.Order());
    }

    [Fact]
    public void ADifferentParserServesNoWordsOfALongerList()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-parser", "balay", "ba");
        AssessWords(seeded, parser, root, limits, "balay");
        File.AppendAllText(parser, " ");

        var second = AssessWords(seeded, parser, root, limits, "balay", "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal(["ba", "balay"], ParsedWordsOf(seeded, second));
    }

    [Fact]
    public void AChangedApprovalOnAServedWordDefeatsPartialReuse()
    {
        using var seeded = NewSeededScratch();
        var word = SeededProject.AnalysedWordForm;
        var (parser, root, limits) = PartialFixture("partial-approval", word, "ba");
        AssessWords(seeded, parser, root, limits, word);
        using (var cache = new FwDataProjectLoader().LoadScratchCache(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(item => item.Form.VernacularDefaultWritingSystem.Text == word);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.DefaultUserAgent.SetEvaluation(wordform.HumanApprovedAnalyses.Single(), Opinions.noopinion));
            new FwDataProjectLoader().Save(cache);
        }

        var second = AssessWords(seeded, parser, root, limits, word, "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Equal(new[] { "ba", word }.Order(StringComparer.Ordinal), ParsedWordsOf(seeded, second));
    }

    [Fact]
    public void ALongerWordListUnderASmallerTimeLimitReusesNothing()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-limit", "balay", "ba");
        AssessWords(seeded, parser, root, limits with { PerWordLimit = TimeSpan.FromSeconds(3) }, "balay");

        var second = AssessWords(seeded, parser, root, limits, "balay", "ba");

        Assert.Equal(0, second.ParseReuse!.ReusedWords);
        Assert.Contains("per-word time limit", second.ParseReuse.Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnApplyBoundRunServesAnOverlappingListOnlyWhenItsGrammarIsTheCurrentOne(bool bound)
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("partial-apply", "balay", "ba", "tao");
        var trial = AssessWords(seeded, parser, root, limits, "balay", "ba");
        // The Trial's evidence was measured on the grammar the Apply saved, not on this Baseline's earlier digest.
        var current = CurrentBaselineToken(seeded.FwDataPath);
        var earlier = JsonSerializer.Serialize(new SIL.Motif.Contract.Baselines.BaselineToken(current.ProjectIdentity,
            "sha256:" + new string('a', 64), current.ProjectionVersion, current.CapturedUtc, current.BundleDigest),
            SIL.Motif.Contract.MotifJson.CreateOptions());
        using (var database = OpenDatabase(seeded.FwDataPath))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Assessments SET BaselineToken = $token";
            command.Parameters.AddWithValue("$token", earlier);
            command.ExecuteNonQuery();
            if (bound)
                new SIL.Motif.Worker.Store.BeforeAssessmentBindingRepository(database).BindAll(
                    trial.AssessmentIds.ToArray(), current.SemanticIdentity);
        }

        var next = AssessWords(seeded, parser, root, limits, "balay", "ba", "tao");

        Assert.Equal(bound ? new ParseReuseReport(2, 1, null) : new ParseReuseReport(0, 3, "no earlier before-evidence for this grammar"),
            next.ParseReuse);
        Assert.Equal(bound ? ["tao"] : ["ba", "balay", "tao"], ParsedWordsOf(seeded, next));
    }

    [Fact]
    public void TheGateJoinKeepsAWholeRunForAShorterListAndCountsWordsNoRunHolds()
    {
        using var seeded = NewSeededScratch();
        var (parser, root, limits) = PartialFixture("gate-join", "balay", "ba", "tao");
        var wide = AssessWords(seeded, parser, root, limits, "balay", "ba");
        var repository = OpenRepository(seeded.FwDataPath);
        var before = repository.Get(wide.Measurements.Single(item => item.Kind == "Correctness").AssessmentId);
        AssessmentRecord Candidate(params string[] words) => repository.Get(Assert.IsType<AssessCommandResponse>(
            AssessCommand.AssessWithLimits(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], words, false, null)),
                root, parser, null, CancellationToken.None, limits, reuseBefore: false).Value)
            .Measurements.Single(item => item.Kind == "Correctness").AssessmentId);

        var shorter = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.MergeCorrectness([before], Candidate("ba"), out var none);
        Assert.NotNull(shorter);
        Assert.Equal(0, none);
        Assert.Equal(["ba"], shorter!.Words!.Select(word => word.Word));

        var longer = SIL.Motif.Commands.Assess.BeforeEvidenceMerge.MergeCorrectness([before], Candidate("balay", "ba", "tao"), out var missing);
        Assert.NotNull(longer);
        Assert.Equal(1, missing);
    }

    private (string Parser, AssessRequest Request, string Root) NetFixture(SeededScratch seeded, string name)
    {
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, name));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        return (parser, new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null)), NewManagedRoot());
    }

    private SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptedSafetyNet AdoptNet(SeededScratch seeded, TrialLimits limits, string parser)
    {
        using var database = OpenDatabase(seeded.FwDataPath);
        return SIL.Motif.Commands.Assess.BeforeAssessmentReuse.AdoptEarlierSafetyNet(
            database, CurrentBaselineToken(seeded.FwDataPath), limits, parser);
    }

    private static SIL.Motif.Contract.Baselines.BaselineToken CurrentBaselineToken(string fwDataPath)
    {
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        using var database = OpenDatabase(fwDataPath);
        return new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentPublished(ProjectWorkspaceKey.Compute(project))!.Token;
    }

    [Fact]
    public void BeforeWithoutCorrectnessReusesVerifiedEvidence()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "no-correctness-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        var scope = new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
            "default", "all", "pangloss", ["ParseTime", "ObjectTiming"], TimeSpan.FromSeconds(1));
        var config = new SIL.Motif.Host.Config.ProjectConfiguration([scope], gateOnRegression: false, purgeOnApply: true);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(config));
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;
        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits, reuseBefore: true);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal([id], second.Value!.AssessmentIds);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("time-limit")]
    [InlineData("work-limit")]
    [InlineData("artifact")]
    [InlineData("missing-artifact")]
    [InlineData("missing-stats")]
    [InlineData("corrupt-stats")]
    [InlineData("stats-schema-11")]
    [InlineData("stats-schema-12")]
    [InlineData("stats-schema-14")]
    [InlineData("stats-semantics")]
    [InlineData("baseline")]
    [InlineData("parser-version")]
    [InlineData("parser-hash")]
    [InlineData("expectations")]
    [InlineData("grammar-format")]
    [InlineData("missing-grammar-format")]
    public void ChangedBeforeInputsCauseANewAssessment(string changed)
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "invalidation-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        var request = new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["balay"], false, null));
        var root = NewManagedRoot();
        var limits = new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
        var first = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits,
            reuseBefore: true);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var id = first.Value!.Measurements.Single(item => item.Kind == "ParseTime").AssessmentId;

        if (changed == "selection") request = request with
            { Selection = new SelectionRequest(false, [], ["mutu"], false, null) };
        if (changed == "time-limit") limits = limits with { PerWordLimit = TimeSpan.FromMilliseconds(500) };
        if (changed == "work-limit") limits = limits with { PerWordParserWorkLimit = new ParserWorkLimit(100) };
        if (changed == "artifact")
        {
            var record = OpenRepository(seeded.FwDataPath).Get(id);
            File.AppendAllText(record.Invocation!.TsvPath, "corruption");
        }
        if (changed == "missing-artifact")
        {
            var record = OpenRepository(seeded.FwDataPath).Get(id);
            File.Delete(record.Invocation!.AnalysesPath!);
        }
        if (changed is "missing-stats" or "corrupt-stats")
        {
            var timingId = first.Value.Measurements.Single(item => item.Kind == "ObjectTiming").AssessmentId;
            var path = OpenRepository(seeded.FwDataPath).Get(timingId).CachePath!;
            Assert.True(File.Exists(path));
            if (changed == "missing-stats") File.Delete(path);
            else File.AppendAllText(path, "damaged bytes");
        }
        if (changed == "parser-version")
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(parser)!, "_fake-pangloss-version"), "pangloss 99.1.0");
        if (changed.StartsWith("stats-", StringComparison.Ordinal))
        {
            var timingId = first.Value.Measurements.Single(item => item.Kind == "ObjectTiming").AssessmentId;
            var path = OpenRepository(seeded.FwDataPath).Get(timingId).CachePath!;
            using (var statistics = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                statistics.Open();
                using var mutate = statistics.CreateCommand();
                mutate.CommandText = changed == "stats-semantics"
                    ? "UPDATE run SET counter_semantics = 7"
                    : "UPDATE cache_identity SET schema_version = $version";
                if (changed != "stats-semantics")
                    mutate.Parameters.AddWithValue("$version", int.Parse(changed.Split('-')[2]));
                Assert.Equal(1, mutate.ExecuteNonQuery());
            }
            using var connection = OpenDatabase(seeded.FwDataPath).OpenConnection();
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE Assessments SET CacheDigest = $digest WHERE AssessmentId = $id";
            update.Parameters.AddWithValue("$digest", BatchInvocationEvidence.DigestFile(path));
            update.Parameters.AddWithValue("$id", timingId);
            Assert.Equal(1, update.ExecuteNonQuery());
        }
        if (changed == "parser-hash") File.AppendAllText(parser, "different executable bytes");
        if (changed == "expectations")
        {
            using var connection = OpenDatabase(seeded.FwDataPath).OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = json_set(EvidenceJson, $path, $value) " +
                "WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);";
            command.Parameters.AddWithValue("$path", "$.ApprovedExpectationsSha256");
            command.Parameters.AddWithValue("$value", "different");
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        if (changed is "grammar-format" or "missing-grammar-format")
        {
            using var connection = OpenDatabase(seeded.FwDataPath).OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = changed == "grammar-format"
                ? "UPDATE AssessmentInvocations SET EvidenceJson = json_set(EvidenceJson, '$.GrammarExportFormat.Version', 2) " +
                    "WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);"
                : "UPDATE AssessmentInvocations SET EvidenceJson = json_remove(EvidenceJson, '$.GrammarExportFormat') " +
                    "WHERE InvocationId = (SELECT InvocationId FROM Assessments WHERE AssessmentId = $id);";
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        if (changed == "baseline")
        {
            NonUndoableUnitOfWorkHelper.Do(seeded.Cache.ActionHandlerAccessor,
                () => seeded.Cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
            new FwDataProjectLoader().Save(seeded.Cache);
            File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);
        }

        var second = AssessCommand.AssessWithLimits(request, root, parser, null, CancellationToken.None, limits,
            reuseBefore: true);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.DoesNotContain(id, second.Value!.AssessmentIds);
        if (changed.StartsWith("stats-", StringComparison.Ordinal))
        {
            var timingId = second.Value.Measurements.Single(item => item.Kind == "ObjectTiming").AssessmentId;
            var path = OpenRepository(seeded.FwDataPath).Get(timingId).CachePath!;
            Assert.Single(PanGlossBatchStatisticsReader.ReadWords(path, ["balay"]));
        }
    }

    [Fact]
    public void FirstRunCapturesABaselineAndRecordsAnAssessmentPerCollectedKind()
    {
        using var seeded = NewSeededScratch();
        var invoker = NewInvoker();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        var response = outcome.Value!;
        Assert.False(response.Baseline.ReusedExistingBytes);
        Assert.Equal(2, response.AssessmentIds.Count);
        Assert.Null(response.GrammarWarnings);

        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Single(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Single(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void ACapitalisedSelectionWordIsAssessedWithItsLowercaseWordformAsARowOfItsOwn()
    {
        using var seeded = NewSeededScratch();
        var parser = FakeParser.Copy(Path.Combine(_managedRootsParent, "lowercase-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        using var invoker = new PanGlossInvoker(parser,
            new MachinePanGlossQueue(["Local\\MotifAssessLowercase-" + Guid.NewGuid().ToString("N")]));
        var assessor = new PanGlossAssessor(new StatsCacheStore(WorkspaceOwnership.Bootstrap(NewManagedRoot())), invoker);
        var progress = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["Balay"], false, null)), NewManagedRoot(), assessor, invoker,
            progress.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var words = outcome.Value!.Words;
        Assert.Equal(["Balay", "balay"], words.Select(word => word.Word));
        Assert.Equal(["no-analysis", "analysed"], words.Select(word => word.Outcome));
        Assert.All(words, word => Assert.True(word.StoredAnalysesAvailable));
        Assert.Equal(["Balay"], OpenRepository(seeded.FwDataPath).Get(outcome.Value.AssessmentIds[0]).Selection.Words);
        Assert.All(progress.Where(item => item.Stage == AssessmentStage.Parsing), item => Assert.Equal((int?)2, item.Total));
    }

    [Fact]
    public void LimitEstimateUsesTheLatestStoredParserStatistics()
    {
        using var seeded = NewSeededScratch();
        var cachePath = Path.Combine(_managedRootsParent, "estimate.sqlite");
        // 2,000 ms over 1,000 parser work is 200 ms for each 100-work attempt.
        WriteStatsCacheWithWork(cachePath, ("motifa", 10, 1, 1000L, 725_001L));
        var cacheDigest = BatchInvocationEvidence.DigestFile(cachePath);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, "motifa", 2000, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")
                {
                    Morphology = new ParseWordEvidence(
                        SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, "motifa", 2000,
                        false, false, false, [], []),
                }],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            AssessmentKind.ObjectTiming => new AssessmentRaw.FileCache(cachePath, cacheDigest),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
        };
        var measured = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);

        var rate = SelectionLimitEstimateQuery.ReadParserAttemptRate(seeded.FwDataPath);
        Assert.True(rate.Succeeded, rate.Refusal?.Message);
        Assert.False(rate.Value!.IsTypicalMachine);
        Assert.Equal(200m, rate.Value.MillisecondsPerAttempt);
        var parseRecord = measured.Value!.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind());
        var parseWord = Assert.Single(OpenRepository(seeded.FwDataPath).Get(parseRecord.AssessmentId).Words!);
        Assert.Equal(1000L, parseWord.ParserWork);
        Assert.Equal(725_001L, parseWord.ElapsedNs);

        var estimate = ParserWorkLimitEstimator.Calculate(new ParserWorkLimit(400), rate.Value);
        Assert.NotNull(estimate);
        Assert.Equal(800m, estimate.EstimatedMilliseconds);
        Assert.Equal(8_000, estimate.PerWordTimeLimitMs);
    }

    [Theory]
    [InlineData(true, "none")]
    [InlineData(false, "tsv")]
    [InlineData(false, "morphology")]
    [InlineData(false, "none")]
    public void ARecoveredRetryIsRecordedWithItsFinalCounters(bool retryStatisticsAvailable, string finalFields)
    {
        using var seeded = NewSeededScratch();
        var cachePath = Path.Combine(_managedRootsParent, "retry-first-pass.sqlite");
        WriteStatsCacheWithWork(cachePath, ("motifa", 11, 2, 777, 725_001L));
        var cacheDigest = BatchInvocationEvidence.DigestFile(cachePath);
        var retryStatistics = retryStatisticsAvailable
            ? new PanGlossWordStatistics(8, 1_200_000L) { ParserWork = 2900 }
            : null;
        var recoveredWord = new WordAnalysis(0, "motifa", 1200, WordOutcome.Analysed, "recovered")
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "motifa", 1200,
                false, false, false, [], []) { Attempts = finalFields == "none" ? null : 29 },
            WasRetried = true,
            ParserWork = finalFields == "tsv" ? 2900 : null,
            RetryStatistics = retryStatistics,
        };
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new BatchAnalysis(
                [recoveredWord], 700, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            AssessmentKind.ObjectTiming => new AssessmentRaw.FileCache(cachePath, cacheDigest),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        int? expectedAttempts = finalFields != "none" ? 29 : null;
        long? expectedWork = retryStatisticsAvailable || finalFields == "tsv" ? 2900 : null;
        var responseWord = Assert.Single(outcome.Value!.Words);
        Assert.Equal(expectedAttempts, responseWord.Attempts);
        Assert.Equal(expectedAttempts, responseWord.Morphology!.Attempts);
        Assert.Equal(retryStatisticsAvailable ? 8 : null, responseWord.Passes);
        Assert.Equal(expectedWork, responseWord.ParserWork);
        var parseMeasurement = Assert.Single(outcome.Value.Measurements, item => item.Kind == "ParseTime");
        var storedWord = Assert.Single(OpenRepository(seeded.FwDataPath).Get(parseMeasurement.AssessmentId).Words!);
        Assert.Equal(expectedAttempts, storedWord.Attempts);
        Assert.Equal(retryStatisticsAvailable ? 8 : null, storedWord.Passes);
        Assert.Equal(expectedWork, storedWord.ParserWork);
        Assert.Equal(expectedAttempts, storedWord.Morphology!.Attempts);
    }

    [Fact]
    public void LimitEstimateUsesTheDocumentedTypicalMachineRateWithoutStoredStatistics()
    {
        using var seeded = NewSeededScratch();

        var rate = SelectionLimitEstimateQuery.ReadParserAttemptRate(seeded.FwDataPath);

        Assert.True(rate.Succeeded, rate.Refusal?.Message);
        Assert.True(rate.Value!.IsTypicalMachine);
        Assert.Equal(ParserWorkLimitEstimator.TypicalMachineMillisecondsPerAttempt,
            rate.Value.MillisecondsPerAttempt);
        var estimate = ParserWorkLimitEstimator.Calculate(ParserWorkLimit.Default, rate.Value);
        Assert.NotNull(estimate);
        Assert.Equal(800, estimate.EstimatedMilliseconds);
        Assert.Equal(8_000, estimate.PerWordTimeLimitMs);
    }

    [Fact]
    public void SavingNoParserWorkLimitStoresNoTimeLimitAndTheDefaultRunUsesNoTimeLimit()
    {
        using var seeded = NewSeededScratch();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [], ["motifa"], null, ParserWorkLimit.Unbounded));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        Assert.Null(saved.Value!.Selection!.PerWordLimitMs);

        AssessmentScope.Words? observedScope = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")],
                null, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Unbounded }),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) =>
            {
                observedScope = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            },
        };

        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.Null(observedScope!.PerWordLimit);
        Assert.Equal(ParserWorkLimit.Unbounded, observedScope.PerWordParserWorkLimit);
    }

    [Fact]
    public void DefaultCollectionIsWordKindsEvenWhenTheAssessorAlsoSupportsPhonologyExamples()
    {
        using var seeded = NewSeededScratch();
        AssessmentScope.Words? observedScope = null;
        var assessor = new FakeAssessor("fake-assessor", [.. CollectedKinds, AssessmentKind.PhonologyExamples], kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")],
                    null, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Unbounded })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) =>
            {
                observedScope = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            },
        };

        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath, new SelectionRequest(false, [], ["motifa"],
            false, null), null, null), NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.DoesNotContain(AssessmentKind.PhonologyExamples, observedScope!.Collect);
        Assert.Contains(AssessmentKind.ParseTime, observedScope.Collect);
    }

    [Fact]
    public void SetLimitsPreservesSelectionInputsAndRefusesAStaleRevision()
    {
        using var seeded = NewSeededScratch();
        var created = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], ["motifa"],
            SelectionLimitPolicy.Explicit(new ParserWorkLimit(321), 750)));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var original = created.Value!.Selection!;

        var changed = SelectionCommands.SetLimits(new SetSelectionLimitsRequest(
            seeded.FwDataPath, original.Name, original.Revision,
            SelectionLimitPolicy.Estimated(new ParserWorkLimit(654))));

        Assert.True(changed.Succeeded, changed.Refusal?.Message);
        Assert.Equal(original.TextIds, changed.Value!.TextIds);
        Assert.Equal(original.AddedWords, changed.Value.AddedWords);
        Assert.Equal(original.Name, changed.Value.Name);
        Assert.Equal(SelectionTimeLimitMode.Estimated, changed.Value.Limits.TimeMode);
        Assert.Null(changed.Value.Limits.ExplicitPerWordLimitMs);
        Assert.Equal(new ParserWorkLimit(654), changed.Value.Limits.PerWordParserWorkLimit);
        Assert.Equal("2", changed.Value.Revision);

        var stale = SelectionCommands.SetLimits(new SetSelectionLimitsRequest(
            seeded.FwDataPath, original.Name, original.Revision,
            SelectionLimitPolicy.Explicit(new ParserWorkLimit(777), 900)));

        Assert.False(stale.Succeeded);
        Assert.Equal("selection.revision-conflict", stale.Refusal!.Code);
        var read = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(seeded.FwDataPath));
        Assert.Equal("2", read.Value!.Selection!.Revision);
        Assert.Equal(new ParserWorkLimit(654), read.Value.Selection.Limits.PerWordParserWorkLimit);
    }

    [Fact]
    public void OverviewReportsSavedSelectionCountsBeforeTheFirstBaseline()
    {
        using var seeded = NewSeededScratch();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Pasted words", [], ["motifa"]));

        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var overview = OverviewCommand.Overview(new OverviewRequest(seeded.FwDataPath));

        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Null(overview.Value!.BaselineToken);
        Assert.Equal(1, overview.Value.SelectionWordCount);
        Assert.Equal(0, overview.Value.SelectionTextCount);
        Assert.Equal(1, overview.Value.SelectionAddedWordCount);
        Assert.Equal(0, overview.Value.TextOccurrenceCount);
    }

    [Fact]
    public void StoredTimingPreservesRuleAndUnattributedParserWork()
    {
        using var seeded = NewSeededScratch();
        var form = SeededProject.AnalysedWordForm;
        var cachePath = Path.Combine(_managedRootsParent, "work-stats.sqlite");
        WriteStatsCache(cachePath, (form, 4, 1, 2, 2_000_000L, 99_000_000L));
        using (var connection = new SqliteConnection($"Data Source={cachePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE word SET work = 19;
                UPDATE fact SET work_steps = 12;
                INSERT INTO object VALUES (2, 'unattributed', 'unattributed', 'Unattributed', 'synthetic');
                INSERT INTO fact VALUES (1, 2, 'unattributed', 0, 0, 7);
                """;
            command.ExecuteNonQuery();
        }
        var digest = BatchInvocationEvidence.DigestFile(cachePath);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, form, 99, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            AssessmentKind.ObjectTiming => new AssessmentRaw.FileCache(cachePath, digest),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [form], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), null, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var stored = assessed.Value!.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind());
        Assert.Equal(19, stored.ObjectTimings.Sum(row => row.ParserWork));

        var timing = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            stored.AssessmentId, By: "rule", ExplicitWords: [form]));
        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.Equal(19, Assert.Single(timing.Value!.Words).ParserWork);
        Assert.Equal(12, Assert.Single(timing.Value.ParserWorkAggregates, row => !row.IsUnattributed).ParserWork);
        Assert.Equal(7, Assert.Single(timing.Value.ParserWorkAggregates, row => row.IsUnattributed).ParserWork);
    }

    [Fact]
    public void DefaultSelectionFeedsAssessOverviewAndStoredTiming()
    {
        using var seeded = NewSeededScratch();
        var set = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], [], 1200, new ParserWorkLimit(4321)));

        Assert.True(set.Succeeded, set.Refusal?.Message);
        var read = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(seeded.FwDataPath));
        Assert.Equal("Default", read.Value!.Selection!.Name);
        Assert.Equal([seeded.Seeded.TextId], read.Value.Selection.TextIds);

        var cachePath = Path.Combine(_managedRootsParent, "stats.sqlite");
        WriteStatsCache(cachePath,
            (SeededProject.AnalysedWordForm, 4, 1, 2, 2_000_000L, 99_000_000L),
            (SeededProject.UnanalysedWordForm, 3, 0, 0, 0L, 15_000_000L));
        var cacheDigest = BatchInvocationEvidence.DigestFile(cachePath);
        AssessmentScope.Words? observedScope = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 99, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial"),
                 new(1, SeededProject.UnanalysedWordForm, 15, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            AssessmentKind.ObjectTiming => new AssessmentRaw.FileCache(cachePath, cacheDigest),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) =>
            {
                observedScope = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            },
        };
        var invoker = new FakeInvoker
        {
            Respond = request => throw new InvalidOperationException(
                $"Assessment must not launch a second PanGloss invocation ({request.Subcommand})."),
        };

        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(), assessor,
            invoker, null, CancellationToken.None);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        Assert.Equal(TimeSpan.FromMilliseconds(1200), observedScope!.PerWordLimit);
        Assert.Equal(4321, observedScope.PerWordParserWorkLimit);
        Assert.Equal([SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm], assessed.Value!.Selection.Words);
        var parseAssessment = assessed.Value.AssessmentIds
            .Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind());
        var parseWords = parseAssessment.Words!;
        Assert.Equal(parseWords.Select(word => word.ProjectStanding),
            assessed.Value.Words.Select(word => word.ProjectStanding));
        Assert.Equal(parseWords.Select(word => word.ReadingGrades),
            assessed.Value.Words.Select(word => word.ReadingGrades));
        Assert.Single(parseAssessment.ObjectTimings);
        Assert.Null(parseAssessment.ObjectTimings.Single(row =>
            row.Word == SeededProject.AnalysedWordForm).Passes);
        Assert.StartsWith("1 search completed; 1 incomplete", assessed.Value.CompletionSummary, StringComparison.Ordinal);
        Assert.Contains("2 words; 1 object timing rows", assessed.Value.SummaryMarkdown, StringComparison.Ordinal);

        var renamed = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Renamed default", [seeded.Seeded.TextId], []));
        Assert.True(renamed.Succeeded, renamed.Refusal?.Message);
        File.SetLastWriteTimeUtc(seeded.FwDataPath,
            assessed.Value.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);
        var fieldWorksSave = new DateTimeOffset(File.GetLastWriteTimeUtc(seeded.FwDataPath), TimeSpan.Zero);
        var overview = OverviewCommand.Overview(new OverviewRequest(seeded.FwDataPath));
        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Equal(fieldWorksSave, overview.Value!.LastFieldWorksSaveUtc);
        Assert.Equal(assessed.Value.Baseline.SourceLastWriteUtc, overview.Value.BaselineSourceLastWriteUtc);
        Assert.True(overview.Value.IsStale);
        Assert.Equal(parseAssessment.AssessmentId, overview.Value.AssessmentId);
        Assert.Equal(2, overview.Value!.SelectionWordCount);
        Assert.Equal(1, overview.Value.SelectionTextCount);
        Assert.Equal(0, overview.Value.SelectionAddedWordCount);
        Assert.Equal(2, overview.Value.TextOccurrenceCount);
        Assert.Equal((0, 0, 0), (overview.Value.AffixFormCount, overview.Value.CompoundRuleCount, overview.Value.PhonologicalRuleCount));
        Assert.Equal(1, overview.Value.TextCoverage.UnknownWords);
        Assert.Equal(1, overview.Value.Accuracy.UnknownWords);
        Assert.Equal(0, overview.Value.Accuracy.Violations);
        Assert.Null(overview.Value.Warnings);
        Assert.Equal(99, overview.Value.Timing.Percentile95Ms);

        var timing = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "all", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 5));
        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        var timingJson = JsonSerializer.SerializeToElement(timing.Value);
        Assert.True(timingJson.TryGetProperty("IsStale", out var isStale));
        Assert.True(isStale.GetBoolean());
        Assert.Equal(2, timing.Value!.WordCount);
        Assert.Equal("Verb template", Assert.Single(timing.Value.Aggregates).Name);
        Assert.Equal("morph_rule", Assert.Single(timing.Value.Aggregates).Kind);
        Assert.Equal(2, Assert.Single(timing.Value.Aggregates).Calls);
        Assert.Single(timing.Value.CostliestWords);
        Assert.Contains(timing.Value.Words, word => word.Word == SeededProject.AnalysedWordForm &&
            word.Completion == TimingCompletion.WorkLimit);

        var parserWorkLimited = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "parser-work-limit", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 5));
        Assert.True(parserWorkLimited.Succeeded, parserWorkLimited.Refusal?.Message);
        Assert.Equal(1, parserWorkLimited.Value!.WordCount);
        Assert.Equal(SeededProject.AnalysedWordForm, Assert.Single(parserWorkLimited.Value.SlowestWords).Word);
        Assert.Equal(TimingCompletion.WorkLimit, Assert.Single(parserWorkLimited.Value.Words).Completion);

        var slowest = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "slowest", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 1));
        Assert.True(slowest.Succeeded, slowest.Refusal?.Message);
        Assert.Equal(1, slowest.Value!.WordCount);
        Assert.Equal(SeededProject.AnalysedWordForm, Assert.Single(slowest.Value.SlowestWords).Word);

        var cell = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "cell:approved:unknown", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 5));
        Assert.True(cell.Succeeded, cell.Refusal?.Message);
        Assert.Equal(1, cell.Value!.WordCount);

        var namedSelection = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            WordSet: "Renamed default", By: "rule", Rule: new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, Top: 5));
        Assert.True(namedSelection.Succeeded, namedSelection.Refusal?.Message);
        Assert.Equal(2, namedSelection.Value!.WordCount);

        var explicitWord = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "all", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 5,
            [SeededProject.UnanalysedWordForm]));
        Assert.True(explicitWord.Succeeded, explicitWord.Refusal?.Message);
        Assert.Equal(1, explicitWord.Value!.WordCount);
        Assert.Equal(SeededProject.UnanalysedWordForm, Assert.Single(explicitWord.Value.SlowestWords).Word);

        var invalidCell = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "cell:not-present:misspelled", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 5));
        Assert.False(invalidCell.Succeeded);
        Assert.Equal(FailureReason.InvalidArgument, invalidCell.Refusal!.Reason);

        using (var database = OpenDatabase(seeded.FwDataPath))
            new NamedSelectionRepository(database).SetDefault("Deleted Text", [Guid.NewGuid()], [],
                SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null);
        var missingText = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            By: "rule", Rule: new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, Top: 5));
        Assert.False(missingText.Succeeded);
        Assert.Equal("selection.text-not-found", missingText.Refusal!.Code);
        var namedSelectionWithExplicitAssessment = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath,
            parseAssessment.AssessmentId, "Renamed default", "rule", new TraceTimingKey("morph_rule", "mrule#0:Verb template") { IdentityQuality = "structural" }, 5));
        Assert.True(namedSelectionWithExplicitAssessment.Succeeded,
            namedSelectionWithExplicitAssessment.Refusal?.Message);
        Assert.Equal(2, namedSelectionWithExplicitAssessment.Value!.WordCount);
        Assert.Empty(invoker.Requests);
    }

    [Fact]
    public void UsesReadsTheDefaultSelectionsStoredAnalysesAndTimingsByIdentity()
    {
        using var seeded = NewSeededScratch();
        Assert.Equal("uses.no-assessment", ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            Words: [SeededProject.AnalysedWordForm])).Refusal?.Code);
        var assessed = AssessForUses(seeded);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var parseAssessmentId = assessed.Value!.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind()).AssessmentId;
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Assessment!;
        var first = evidence.Words.Single(word => word.Word == SeededProject.AnalysedWordForm)
            .StoredAnalyses.Single().Morphs[0];
        Assert.Equal(_pristine.Seed.FirstLexemeFormId.ToString("D"), first.AllomorphId, ignoreCase: true);

        var uses = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            ObjectUseRef.ForMorpheme(first) with { TimingKind = "morph_rule", TimingKey = "mrule#0:Verb template" },
            [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm, "absent"]));

        Assert.True(uses.Succeeded, uses.Refusal?.Message);
        Assert.Equal(parseAssessmentId, uses.Value!.AssessmentId);
        Assert.Equal([(SeededProject.AnalysedWordForm, "Lost")],
            uses.Value.Uses!.Words.Select(word => (word.Row.Word, word.Row.Meaning)));
        Assert.Equal([(SeededProject.AnalysedWordForm, 2, 2_000_000L)],
            uses.Value.RanIn!.Words.Select(word => (word.Row.Word, word.Calls, word.ElapsedNs)));
        Assert.Empty(uses.Value.Shared!);
        Assert.Equal(["absent"], uses.Value.UnknownWords);
        var otherEntry = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            new ObjectUseRef { AllomorphId = _pristine.Seed.SecondLexemeFormId.ToString("D"), GrammaticalInfoId = first.GrammaticalInfoId }));
        Assert.Empty(otherEntry.Value!.Uses!.Words);
        Assert.Equal("uses.invalid-request",
            ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath, new ObjectUseRef { Label = "kat" })).Refusal?.Code);
    }

    [Fact]
    public void UsesReadsAMorphemesFactsFromTheBaselineAndTimesAStemUnderItsEntry()
    {
        using var seeded = NewSeededScratch();
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");
        var assessed = AssessForUses(seeded, "lex_entry", entryKey);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var first = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Assessment!.Words
            .Single(word => word.Word == SeededProject.AnalysedWordForm).StoredAnalyses.Single().Morphs[0];

        var uses = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath, ObjectUseRef.ForMorpheme(first)));

        Assert.True(uses.Succeeded, uses.Refusal?.Message);
        Assert.Equal(("lex_entry", entryKey), (uses.Value!.Ref!.TimingKind, uses.Value.Ref.TimingKey));
        Assert.Equal([(SeededProject.AnalysedWordForm, 2, 2_000_000L)],
            uses.Value.RanIn!.Words.Select(word => (word.Row.Word, word.Calls, word.ElapsedNs)));
        var facts = uses.Value.Facts!;
        Assert.Equal((SeededProject.FirstForm, "stem"), (facts.Entry!.Headword, facts.Entry.MorphType));
        Assert.Equal(("Lexicon Edit", entryKey), (facts.Entry.FieldWorks!.ToolName, facts.Entry.FieldWorks.ObjectId));
        Assert.Equal("lexiconEdit", FieldWorksLinks.ToolOf(facts.Entry.FieldWorks.Link));
        Assert.Equal([("1", SeededProject.FirstGloss)], facts.Senses.Select(sense => (sense.Number, sense.Gloss)));
        Assert.Equal(("stem", "SeededNoun"), (facts.GrammaticalInfo!.Kind, facts.GrammaticalInfo.Category!.Name));
        Assert.Equal([(SeededProject.FirstForm, true)], facts.Allomorphs.Select(allomorph => (allomorph.Form, allomorph.IsAsked)));

        var named = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            ObjectUseRef.ForMorpheme(first) with { TimingKind = "morph_rule", TimingKey = "mrule#0:Verb template" }));
        Assert.Equal("mrule#0:Verb template", named.Value!.Ref!.TimingKey);
        Assert.Empty(named.Value.RanIn!.Words);
        var words = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath, Words: [SeededProject.AnalysedWordForm]));
        Assert.Null(words.Value!.Facts);
        var absent = ObjectUsesQuery.Query(new ObjectUsesRequest(seeded.FwDataPath,
            new ObjectUseRef { AllomorphId = Guid.NewGuid().ToString("D") }));
        Assert.Null(absent.Value!.Facts);
        Assert.Null(absent.Value.RanIn);
    }

    [Fact]
    public void InspectResolvesAnAuthoredLexicalEntryFromTimingToItsBaselineFacts()
    {
        using var seeded = NewSeededScratch();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(seeded.FwDataPath), NewManagedRoot()).Succeeded);
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");
        var key = new TraceTimingKey("lex_entry", entryKey);

        var inspected = InspectQuery.Query(new InspectRequest(seeded.FwDataPath,
            InspectorSubject.Rule(key, identityQuality: "authored")));

        Assert.True(inspected.Succeeded, inspected.Refusal?.Message);
        var response = inspected.Value!;
        Assert.Equal(InspectorResolution.Resolved, response.Resolution);
        Assert.Equal(InspectorSectionStatus.Available, response.Facts.Status);
        Assert.Equal(entryKey, response.Facts.Value!.Entry!.Id);
        Assert.Equal(SeededProject.FirstForm, response.Facts.Value.Entry.Headword);
        Assert.Equal("Lexicon Edit", response.Facts.Value.Entry.FieldWorks!.ToolName);
        Assert.Equal(key, response.TimingKey);
    }

    [Fact]
    public void TimingNamesAnAuthoredLexicalEntryByItsFormAndGloss()
    {
        using var seeded = NewSeededScratch();
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");
        var assessed = AssessForUses(seeded, "lex_entry", entryKey);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var parseId = assessed.Value!.Measurements.Single(row => row.Kind == "ParseTime").AssessmentId;

        var timing = TimingCommand.Timing(new TimingRequest(
            seeded.FwDataPath, parseId, WordSet: "Default", By: "rule"));

        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        var entry = Assert.Single(timing.Value!.Aggregates);
        Assert.Equal("lex_entry", entry.Kind);
        Assert.Equal(entryKey, entry.Key);
        Assert.Equal($"{SeededProject.FirstForm} · {SeededProject.FirstGloss}", entry.Name);
    }

    [Fact]
    public void InspectReadsAMorphemesBaselineFactsBeforeAnyParseAllWords()
    {
        using var seeded = NewSeededScratch();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(seeded.FwDataPath), NewManagedRoot()).Succeeded);
        var entryKey = _pristine.Seed.FirstEntryId.ToString("D");

        var inspected = InspectQuery.Query(new InspectRequest(seeded.FwDataPath,
            InspectorSubject.Morpheme(_pristine.Seed.FirstLexemeFormId.ToString("D"), null, SeededProject.FirstForm, identityQuality: "authored")!));

        Assert.True(inspected.Succeeded, inspected.Refusal?.Message);
        var response = inspected.Value!;
        Assert.Equal(InspectorResolution.Resolved, response.Resolution);
        Assert.Null(response.AssessmentId);
        Assert.Equal(CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Baseline!.Token.BundleDigest,
            response.BaselineDigest);
        Assert.Equal(InspectorSectionStatus.Available, response.Facts.Status);
        Assert.Equal(SeededProject.FirstForm, response.Facts.Value!.Entry!.Headword);
        Assert.Equal(new TraceTimingKey("lex_entry", entryKey), response.TimingKey);
        Assert.Equal(InspectorSectionStatus.Absent, response.Uses.Status);
        Assert.Equal(InspectorSectionStatus.Absent, response.RanIn.Status);
        Assert.Contains("Parse all words", response.Uses.Reason, StringComparison.Ordinal);
        Assert.Equal(InspectorSectionStatus.Absent, response.Warnings.Status);
    }

    [Fact]
    public void InspectNeverJoinsOneEntrysAllomorphToAnothersGrammaticalInfoNorFillsAnIdItCouldNotFind()
    {
        using var seeded = NewSeededScratch();
        Assert.True(AssessForUses(seeded).Succeeded);
        var first = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath).Value!.Assessment!.Words
            .Single(word => word.Word == SeededProject.AnalysedWordForm).StoredAnalyses.Single().Morphs[0];
        InspectResponse Inspect(InspectorSubject subject)
        {
            var outcome = InspectQuery.Query(new InspectRequest(seeded.FwDataPath, subject));
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return outcome.Value!;
        }

        var mixed = Inspect(InspectorSubject.Morpheme(_pristine.Seed.SecondLexemeFormId.ToString("D"), first.GrammaticalInfoId, identityQuality: "authored")!);
        Assert.Equal(InspectorResolution.Contradictory, mixed.Resolution);
        Assert.Equal(InspectorSectionStatus.Absent, mixed.Facts.Status);
        Assert.Null(mixed.Facts.Value);
        Assert.Equal(InspectorSectionStatus.Available, mixed.Uses.Status);
        Assert.Empty(mixed.Uses.Value!.Words);
        Assert.Null(mixed.TimingKey);

        var missing = Inspect(InspectorSubject.Morpheme(first.AllomorphId, Guid.NewGuid().ToString("D"), identityQuality: "authored")!);
        Assert.Equal(InspectorResolution.NotInBaseline, missing.Resolution);
        Assert.Null(missing.Facts.Value);

        var whole = Inspect(InspectorSubject.Morpheme(first)!);
        Assert.Equal(InspectorResolution.Resolved, whole.Resolution);
        Assert.Equal([(SeededProject.AnalysedWordForm, "Lost")],
            whole.Uses.Value!.Words.Select(word => (word.Row.Word, word.Row.Meaning)));

        var rule = Inspect(InspectorSubject.Rule(new TraceTimingKey("morph_rule", "mrule#0:Verb template"), "Verb template",
            identityQuality: "structural"));
        Assert.Equal(InspectorResolution.NotAuthored, rule.Resolution);
        Assert.Equal(InspectorSectionStatus.Absent, rule.Facts.Status);
        Assert.Equal(InspectorSectionStatus.Unsupported, rule.Uses.Status);
        Assert.Equal([(SeededProject.AnalysedWordForm, 2, 2_000_000L)],
            rule.RanIn.Value!.Words.Select(word => (word.Row.Word, word.Calls, word.ElapsedNs)));

        var slot = Inspect(new InspectorSubject(InspectorSubjectKind.Slot) { ObjectId = Guid.NewGuid().ToString("D") });
        Assert.Equal(InspectorResolution.Unsupported, slot.Resolution);
        Assert.Equal(InspectorSectionStatus.Unsupported, slot.Facts.Status);
        Assert.Equal(InspectorSectionStatus.Unsupported, slot.RanIn.Status);
        Assert.Null(slot.TimingKey);
    }

    [Fact]
    public void TimingOverlaysRerunRowsAndLabelsTimeoutWithoutMorphology()
    {
        using var seeded = NewSeededScratch();
        var run = 0;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ++run == 1
                    ? [new(0, "motifa", 99, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial"),
                       new(1, "motifb", 50, SIL.Motif.Host.Parser.WordOutcome.TimedOut, "partial")]
                    : [new(0, "motifa", 10, SIL.Motif.Host.Parser.WordOutcome.Analysed, "finished")],
                1000, seeded.FwDataPath, [])),
            AssessmentKind.ObjectTiming => TimingCache(),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
        };
        AssessmentRaw TimingCache()
        {
            var path = Path.Combine(_managedRootsParent, $"timing-overlay-{run}.sqlite");
            if (run == 1)
                WriteStatsCache(path, ("motifa", 4, 1, 2, 2_000_000, 99_000_000),
                    ("motifb", 3, 0, 3, 3_000_000, 50_000_000));
            else
                WriteStatsCache(path, 10_000_000L, ("motifa", 8, 1, 5, 8_000_000));
            return new AssessmentRaw.FileCache(path, BatchInvocationEvidence.DigestFile(path));
        }
        var initial = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var rerun = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(rerun.Succeeded, rerun.Refusal?.Message);
        var initialId = initial.Value!.Measurements.Single(row => row.Kind == "ParseTime").AssessmentId;
        var rerunId = rerun.Value!.Measurements.Single(row => row.Kind == "ParseTime").AssessmentId;

        var timing = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath, initialId,
            By: "rule", OverrideAssessmentIds: [rerunId]));

        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.Equal(2, timing.Value!.WordCount);
        Assert.Equal("Finished", timing.Value.Words.Single(word => word.Word == "motifa").Completion);
        Assert.Equal(10, timing.Value.Words.Single(word => word.Word == "motifa").ElapsedMs);
        Assert.Equal(TimingCompletion.TimeSafetyNet, timing.Value.Words.Single(word => word.Word == "motifb").Completion);
        Assert.Equal(30, timing.Value.MedianMs);
        Assert.Equal(11, Assert.Single(timing.Value.Aggregates).SelfMs);
    }

    [Fact]
    public void TimingKeepsTwoObjectsWithOneLabelApartAndNeverSelectsTheirLabel()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, "motifa", 10, SIL.Motif.Host.Parser.WordOutcome.Analysed, "finished")],
                1000, seeded.FwDataPath, [])),
            AssessmentKind.ObjectTiming => TimingCache(),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
        };
        AssessmentRaw TimingCache()
        {
            var path = Path.Combine(_managedRootsParent, "timing-shared-label.sqlite");
            WriteStatsCache(path, 8_000_000L, ("motifa", 4, 1, 2, 2_000_000));
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO object VALUES (2, 'mrule#1:Verb template', 'morph_rule', 'Verb template', 'structural');
                    INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns) SELECT word_id, 2, 'analysis', 3, 4000000 FROM word WHERE form = 'motifa';
                    """;
                command.ExecuteNonQuery();
            }
            return new AssessmentRaw.FileCache(path, BatchInvocationEvidence.DigestFile(path));
        }
        var assessed = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var parseId = assessed.Value!.Measurements.Single(row => row.Kind == "ParseTime").AssessmentId;

        var byRule = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath, parseId, By: "rule"));
        var shared = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath, parseId, By: "rule",
            Rule: new TraceTimingKey("morph_rule", "Verb template") { IdentityQuality = "structural" }));
        var keyed = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath, parseId, By: "rule",
            Rule: new TraceTimingKey("morph_rule", "mrule#1:Verb template") { IdentityQuality = "structural" }));

        Assert.True(byRule.Succeeded, byRule.Refusal?.Message);
        Assert.Equal(["mrule#1:Verb template", "mrule#0:Verb template"], byRule.Value!.Aggregates.Select(row => row.Key));
        Assert.Equal([0.5, 0.25], byRule.Value.Aggregates.Select(row => row.ShareOfWordTime!.Value));
        Assert.Equal(8, byRule.Value.Attribution.WordTimeMs);
        Assert.Equal(2, byRule.Value.Attribution.NotAttributedMs);
        Assert.True(shared.Succeeded, shared.Refusal?.Message);
        Assert.Empty(shared.Value!.CostliestWords);
        Assert.True(keyed.Succeeded, keyed.Refusal?.Message);
        Assert.Equal(4, Assert.Single(keyed.Value!.CostliestWords).SelfMs);
    }

    [Fact]
    public void MissingBatchStatisticsForASelectedWordRefusesTheAssessment()
    {
        using var seeded = NewSeededScratch();
        var cachePath = Path.Combine(_managedRootsParent, "missing-word-stats.sqlite");
        WriteStatsCache(cachePath, (SeededProject.AnalysedWordForm, 4, 1, 2, 2_000_000L));
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ObjectTiming
                ? new AssessmentRaw.FileCache(cachePath, BatchInvocationEvidence.DigestFile(cachePath))
                : new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig"),
                     new(1, SeededProject.UnanalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "-")],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 }))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
        };
        var request = new SelectionRequest(false, [],
            [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm], false, null);
        var invoker = NewInvoker();

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath, request), NewManagedRoot(),
            assessor, invoker, null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains(SeededProject.UnanalysedWordForm, outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Empty(invoker.Requests);
        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
        using var database = OpenDatabase(seeded.FwDataPath);
        var project = new ProjectLocator(Path.GetFullPath(seeded.FwDataPath),
            Path.GetFileNameWithoutExtension(seeded.FwDataPath));
        Assert.Empty(new RetainedInvocationRepository(database).List(ProjectWorkspaceKey.Compute(project)));
    }

    [Fact]
    public void MissingInvocationEvidenceRefusesBeforeRecordingAssessments()
    {
        using var seeded = NewSeededScratch();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            new FakeAssessor("missing-evidence", CollectedKinds), NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.invocation-inconsistent", outcome.Refusal!.Code);
        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void InvocationEvidenceProducesAQueryableRetainedAggregateWithSelectionDescriptor()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds)
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate)
        };

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath,
                new SelectionRequest(false, [], ["motifa"], false, null)), NewManagedRoot(), assessor,
            NewInvoker(), onProgress: null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.NotEmpty(response.InvocationId);
        Assert.All(response.Measurements, measurement =>
            Assert.Equal(response.InvocationId, measurement.InvocationId));
        Assert.NotNull(response.SelectionDescriptor);
        Assert.Equal(["motifa"], response.SelectionDescriptor!.PastedWords);

        var project = new ProjectLocator(Path.GetFullPath(seeded.FwDataPath),
            Path.GetFileNameWithoutExtension(seeded.FwDataPath));
        using var database = MotifDatabase.OpenOwned(
            ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var retained = new RetainedInvocationRepository(database).Get(response.InvocationId!);
        Assert.Equal(response.InvocationId, retained.InvocationId);
        Assert.Equal(2, retained.Members.Count);
        Assert.Equal(2, retained.Assessments.Count);
        Assert.All(retained.Assessments, assessment =>
            Assert.Equal(response.InvocationId, assessment.Invocation!.InvocationId));
        Assert.All(retained.Assessments, assessment =>
            Assert.Equal(assessment.Invocation!.SourceBytesSha256, assessment.GrammarSourceSha256));
        var listed = new RetainedInvocationRepository(database).List(retained.ProjectKey);
        Assert.All(listed.Single().Assessments, assessment => Assert.Null(assessment.Words));
        Assert.Equal(response.Baseline.Token, retained.BaselineToken);
    }


    [Fact]
    public void PartialFindingsRemainIncompleteInTheResponseAndStoredWord()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 700, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial-match"),
                     new(1, "motifb", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                 : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate)
        };
        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.StartsWith("1 search completed; 1 incomplete", response.CompletionSummary);
        Assert.True(response.Words[0].IsIncomplete);
        Assert.StartsWith("INCOMPLETE", response.Words[0].CompletionStatus);
        Assert.Equal("partial-match", response.Words[0].RawSignature);
        Assert.False(response.Words[1].IsIncomplete);
        var timing = response.Measurements.Single(item => item.Kind == "ParseTime");
        var stored = OpenRepository(seeded.FwDataPath).Get(timing.AssessmentId).Words!;
        Assert.Equal("capped", stored[0].Outcome);
        Assert.Equal("partial-match", stored[0].RawSignature);
        Assert.Empty(stored[0].Analyses);
    }

    // The project's default scope chooses the kinds; ParseTime is always collected because Assess reports it.
    [Theory]
    [InlineData("ParseTime", "ParseTime", null)]
    [InlineData("ObjectTiming", "ParseTime,ObjectTiming", null)]
    [InlineData("ParseTime,Correctness", null, "Correctness")]
    [InlineData("ParseTime,Bogus", null, "Bogus")]
    public void TheProjectScopesCollectListChoosesWhatAssessCollects(string collect, string? expected, string? refusedKind)
    {
        using var seeded = NewSeededScratch();
        var configured = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
                SIL.Motif.Host.Config.AssessmentScopeConfiguration.DefaultName, "all", "pangloss", collect.Split(','),
                TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 500000)],
            gateOnRegression: false, purgeOnApply: true);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(configured));
        AssessmentScope.Words? seen = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    2500, seeded.FwDataPath, []) { PerWordParserWorkLimit = 500000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) =>
            {
                seen = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            }
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null), null, null), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        if (refusedKind is not null)
        {
            Assert.False(outcome.Succeeded);
            Assert.Contains(refusedKind, outcome.Refusal!.Message, StringComparison.Ordinal);
            Assert.Null(seen);
            return;
        }
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(expected!.Split(','), seen!.Collect.Select(kind => kind.ToString()));
    }

    [Theory]
    [InlineData(null, null, null, 50_000_000, 200_000)]
    [InlineData(4000, 15_000_000, null, 15_000_000, 4000)]
    [InlineData(4000, 15_000_000, 75_000_000, 75_000_000, 4000)]
    public void TheRunUsesRequestLimitsBeforeProjectConfiguredLimits(
        int? requestedMs, int? selectionParserWorkLimit, int? requestParserWorkLimit, int expectedParserWorkLimit, int expectedMs)
    {
        using var seeded = NewSeededScratch();
        var configured = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
                SIL.Motif.Host.Config.AssessmentScopeConfiguration.DefaultName, "all", "pangloss", [],
                TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 50_000_000)],
            gateOnRegression: false, purgeOnApply: true);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(configured));
        AssessmentScope.Words? seen = null;
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    requestedMs ?? 2500, seeded.FwDataPath, []) { PerWordParserWorkLimit = expectedParserWorkLimit })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) =>
            {
                seen = (AssessmentScope.Words)scope;
                return FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate);
            }
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null,
                PerWordParserWorkLimit: selectionParserWorkLimit is { } selectionSteps ? new ParserWorkLimit(selectionSteps) : null),
            requestedMs,
            requestParserWorkLimit is { } requestSteps ? new ParserWorkLimit(requestSteps) : null), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), seen!.PerWordLimit);
        Assert.Equal(expectedParserWorkLimit, seen.PerWordParserWorkLimit);
    }

    [Fact]
    public void AWordWithReadingsThatAlsoHitALimitCountsAsIncomplete()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 1010, SIL.Motif.Host.Parser.WordOutcome.Analysed, "found-then-stopped")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, "motifa", 1010, false, true, false,
                            [new ParseAnalysis([
                                new("11111111-1111-1111-1111-111111111111",
                                    "22222222-2222-2222-2222-222222222222", null, null)])], [])
                    },
                     new(1, "motifb", 12, SIL.Motif.Host.Parser.WordOutcome.Analysed, "complete-match")],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate)
        };
        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb"], false, null)), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        // The readings it found are real, but the search stopped early, so more may exist: Statistics agrees.
        Assert.Equal("analysed", response.Words[0].Outcome);
        Assert.True(response.Words[0].IsIncomplete);
        Assert.Equal("INCOMPLETE — parsing did not finish (time safety net)", response.Words[0].CompletionStatus);
        Assert.StartsWith("1 search completed; 1 incomplete", response.CompletionSummary);
    }

    [Fact]
    public void ResponseRetainsOrderedReadingsPartialEvidenceAndSharedGrammarWarnings()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, "motifa", 15, SIL.Motif.Host.Parser.WordOutcome.Analysed, "reading")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, "motifa", 15, false, false, false,
                            [
                                new ParseAnalysis([
                                    new("11111111-1111-1111-1111-111111111111",
                                        "22222222-2222-2222-2222-222222222222", null, "guess-a"),
                                    new("33333333-3333-3333-3333-333333333333",
                                        "44444444-4444-4444-4444-444444444444",
                                        "55555555-5555-5555-5555-555555555555", null)]),
                                new ParseAnalysis([
                                    new("66666666-6666-6666-6666-666666666666",
                                        "77777777-7777-7777-7777-777777777777", null, null),
                                ]),
                            ], [])
                    },
                    new(1, "motifb", 700, SIL.Motif.Host.Parser.WordOutcome.Capped, "partial")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 1, "motifb", 700, true, false, false,
                            [new ParseAnalysis([
                                new("88888888-8888-8888-8888-888888888888",
                                    "99999999-9999-9999-9999-999999999999", null, null),
                            ])], [])
                    },
                    new(2, "motifc", 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "unavailable")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 2, "motifc", 5, false, false, false, [],
                            ["source identity unavailable"])
                    },
                    new(3, "motifd", 5, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "-") ,
                    new(4, "motife", 0, SIL.Motif.Host.Parser.WordOutcome.Skipped, "invalid")
                    {
                        Morphology = new ParseWordEvidence(
                            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 4, "motife", 0,
                            false, false, true, [], [])
                    }], 1000, seeded.FwDataPath, [])
                    { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate) with
            {
                GrammarWarnings = "warning: dropped allomorph\nwarning: missing boundary marker",
            },
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["motifa", "motifb", "motifc", "motifd", "motife"], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.Equal(["warning: dropped allomorph", "warning: missing boundary marker"], response.GrammarWarnings);
        var morphology = response.Words[0].Morphology!;
        Assert.Equal(2, morphology.Analyses.Count);
        Assert.Equal(2, morphology.Analyses[0].Morphs.Count);
        Assert.Equal(
            ["11111111-1111-1111-1111-111111111111", "33333333-3333-3333-3333-333333333333",
                "66666666-6666-6666-6666-666666666666"],
            morphology.Analyses.SelectMany(analysis => analysis.Morphs)
                .Select(morph => morph.Form));
        Assert.Equal("guess-a", morphology.Analyses[0].Morphs[0].GuessedString);
        Assert.True(response.Words[1].IsIncomplete);
        Assert.Single(response.Words[1].Morphology!.Analyses);
        Assert.Equal("source identity unavailable", response.Words[2].Morphology!.Unavailable.Single());
        Assert.Equal("analysed", response.Words[2].Outcome);
        Assert.Equal("Morphology evidence unavailable.", response.Words[3].EvidenceStatus);
        Assert.Equal("Morphology evidence unavailable: invalid shape.", response.Words[4].EvidenceStatus);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AssessmentCapturesEveryMatchedOpinionAndNumericQueriesUseIt(bool undecided, bool incomplete)
    {
        using var seeded = NewSeededScratch();
        ApprovedMorphology disapprovedMorphology;
        using (var cache = new FwDataProjectLoader().LoadScratchCache(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(word => word.Form.VernacularDefaultWritingSystem.Text == SeededProject.AnalysedWordForm);
            var source = wordform.HumanApprovedAnalyses.Single();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                if (undecided) cache.LangProject.DefaultUserAgent.SetEvaluation(source, Opinions.noopinion);
                var disapproved = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(disapproved);
                foreach (var original in undecided ? source.MorphBundlesOS.Take(1) : source.MorphBundlesOS)
                {
                    var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                    disapproved.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = original.MorphRA;
                    bundle.MsaRA = original.MsaRA;
                }
                cache.LangProject.DefaultUserAgent.SetEvaluation(disapproved, Opinions.disapproves);
            });
            disapprovedMorphology = Assert.Single(ApprovedMorphologyReader.ReadDisapproved(cache)[SeededProject.AnalysedWordForm]);
            new FwDataProjectLoader().Save(cache);
        }
        var morphology = new ParseWordEvidence(SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0,
            SeededProject.AnalysedWordForm, 5, incomplete, false, false,
            [new ParseAnalysis(disapprovedMorphology.Morphs.Select(morph =>
                new ParseMorph(morph.Form, morph.Msa, morph.InflType, null)).ToArray())], []);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind == AssessmentKind.ParseTime
            ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig")
                    { Morphology = morphology }], 1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
            : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var row = Assert.Single(outcome.Value!.Words);
        Assert.Equal(incomplete ? WordRowOutcome.Stopped : WordRowOutcome.Different, row.Comparison!.Outcome);
        Assert.Single(row.Comparison.RebuiltDisapproved);
        if (!incomplete && undecided) Assert.Equal("Your undecided analysis wasn't built", row.Comparison.Detail);
        if (!undecided) Assert.Equal(2, Assert.Single(row.Comparison.Readings).Matches.Count);
        var parse = outcome.Value.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
            .Single(record => record.Kind == AssessmentKinds.ParseTime);
        var stored = Assert.Single(parse.Words!);
        Assert.NotNull(stored.AnalysisComparison);
        Assert.Equal(ProjectionJson.Serialize(row.AnalysisComparison), ProjectionJson.Serialize(stored.AnalysisComparison));
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [], [SeededProject.AnalysedWordForm])).Succeeded);
        var current = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(current.Succeeded, current.Refusal?.Message);
        Assert.Equal(ProjectionJson.Serialize(row.Comparison), ProjectionJson.Serialize(Assert.Single(current.Value!.Assessment!.Words).Comparison));
        var overview = OverviewCommand.Overview(new OverviewRequest(seeded.FwDataPath));
        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Equal(incomplete ? 0 : 1, overview.Value!.Accuracy.Violations);
        Assert.Equal(1, overview.Value.Accuracy.RejectedAnalysesRebuilt);
        var cell = new TimingWordSet.MatrixCell(undecided ? TimingStanding.Candidate : TimingStanding.Approved,
            incomplete ? CompareColumnKind.Timeout : CompareColumnKind.NoMatch);
        var timing = TimingCommand.Timing(new TimingRequest(seeded.FwDataPath, WordSet: cell.ToWireValue()));
        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.Equal(1, timing.Value!.WordCount);
    }

    [Fact]
    public void AReadingMatchingACandidateIsGradedCandidate()
    {
        using var seeded = NewSeededScratch();
        string firstMorph, firstMsa;
        IReadOnlyList<ApprovedMorphology> approvedExpectations;
        using (var cache = new FwDataProjectLoader().LoadScratchCache(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(w => w.Form.VernacularDefaultWritingSystem?.Text == SeededProject.AnalysedWordForm);
            var approved = wordform.HumanApprovedAnalyses.Single();
            firstMorph = approved.MorphBundlesOS[0].MorphRA!.Guid.ToString("D");
            firstMsa = approved.MorphBundlesOS[0].MsaRA!.Guid.ToString("D");

            // A second analysis nobody has approved or rejected: a candidate.
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var candidate = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(candidate);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                candidate.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = approved.MorphBundlesOS[0].MorphRA;
                bundle.MsaRA = approved.MorphBundlesOS[0].MsaRA;
            });
            new FwDataProjectLoader().Save(cache);
            approvedExpectations = ApprovedMorphologyReader.Read(cache)[SeededProject.AnalysedWordForm];
            Assert.Single(ApprovedMorphologyReader.ReadCandidates(cache)[SeededProject.AnalysedWordForm]);
        }

        var morphology = new ParseWordEvidence(
            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, SeededProject.AnalysedWordForm, 5, false, false, false,
            [new ParseAnalysis([new ParseMorph(firstMorph, firstMsa, null, null)])], []);
        var correctness = SIL.Motif.Host.Parser.MorphologyCorrectness.Compare(morphology, approvedExpectations);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig")
                        { Morphology = morphology, Correctness = correctness }],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var word = Assert.Single(outcome.Value!.Words);
        Assert.Equal(["candidate"], word.ReadingGrades);
        // The word still stands as approved: an approval outranks a candidate.
        Assert.Equal(ProjectStanding.Approved, word.ProjectStanding);
    }

    [Fact]
    public void ReadingsAreGradedAndMissedApprovedListsWhatTheParserDidNotProduce()
    {
        using var seeded = NewSeededScratch();
        string firstMorph, firstMsa, secondMorph, secondMsa;
        var expectedAnalysisId = string.Empty;
        IReadOnlyList<ApprovedMorphology> approvedExpectations;
        using (var cache = new FwDataProjectLoader().LoadScratchCache(seeded.FwDataPath))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(w => w.Form.VernacularDefaultWritingSystem?.Text == SeededProject.AnalysedWordForm);
            var approved = wordform.HumanApprovedAnalyses.Single();
            expectedAnalysisId = CanonicalId.FromGuid(approved.Guid).Value;
            firstMorph = approved.MorphBundlesOS[0].MorphRA!.Guid.ToString("D");
            firstMsa = approved.MorphBundlesOS[0].MsaRA!.Guid.ToString("D");
            secondMorph = approved.MorphBundlesOS[1].MorphRA!.Guid.ToString("D");
            secondMsa = approved.MorphBundlesOS[1].MsaRA!.Guid.ToString("D");

            // A second analysis on the same wordform, explicitly disapproved rather than left with no opinion.
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var disapproved = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(disapproved);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                disapproved.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = approved.MorphBundlesOS[0].MorphRA;
                bundle.MsaRA = approved.MorphBundlesOS[0].MsaRA;
                cache.LangProject.DefaultUserAgent.SetEvaluation(disapproved, Opinions.disapproves);
            });
            new FwDataProjectLoader().Save(cache);
            approvedExpectations = ApprovedMorphologyReader.Read(cache)[SeededProject.AnalysedWordForm];
        }

        var morphology = new ParseWordEvidence(
            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, SeededProject.AnalysedWordForm, 5, false, false, false,
            [
                new ParseAnalysis([new ParseMorph(firstMorph, firstMsa, null, null)]),
                new ParseAnalysis([new ParseMorph(
                    "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", null, null)]),
            ], []);
        var correctness = SIL.Motif.Host.Parser.MorphologyCorrectness.Compare(morphology, approvedExpectations);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig")
                        { Morphology = morphology, Correctness = correctness }],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var word = Assert.Single(outcome.Value!.Words);
        Assert.Equal(["disapproved", "no-opinion"], word.ReadingGrades);
        Assert.Equal(ProjectStanding.Approved, word.ProjectStanding);
        var missed = Assert.Single(word.MissedApproved!);
        Assert.NotNull(word.FixFirst);
        Assert.Equal(2, missed.Morphs.Count);
        Assert.Equal(SeededProject.FirstForm, missed.Morphs[0].Form);
        Assert.Equal(SeededProject.FirstGloss, missed.Morphs[0].Gloss);
        Assert.Equal(SeededProject.SecondForm, missed.Morphs[1].Form);
        Assert.Equal(SeededProject.SecondGloss, missed.Morphs[1].Gloss);
        Assert.Equal(expectedAnalysisId, missed.StoredAnalysisId);
        Assert.Equal(expectedAnalysisId, word.ExpectedAnalysis!.StoredAnalysisId);
        Assert.Equal("approved", word.ExpectedAnalysis.StoredAnalysisOpinion);
    }

    [Fact]
    public void ExpectedAnalysisUsesTheUniqueStoredCandidateWhenNoAnalysisIsApproved()
    {
        using var seeded = NewSeededScratch();
        var expectedAnalysisId = string.Empty;
        using (var cache = new FwDataProjectLoader().LoadScratchCache(seeded.FwDataPath))
        {
            var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances();
            var wordform = wordforms.Single(item =>
                item.Form.VernacularDefaultWritingSystem?.Text == SeededProject.UnanalysedWordForm);
            var source = wordforms.Single(item =>
                item.Form.VernacularDefaultWritingSystem?.Text == SeededProject.AnalysedWordForm)
                .HumanApprovedAnalyses.Single();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var candidate = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(candidate);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                candidate.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = source.MorphBundlesOS[0].MorphRA;
                bundle.MsaRA = source.MorphBundlesOS[0].MsaRA;
                expectedAnalysisId = CanonicalId.FromGuid(candidate.Guid).Value;
            });
            new FwDataProjectLoader().Save(cache);
        }

        var morphology = new ParseWordEvidence(
            SIL.Motif.Host.Parser.ParseMorphEvidence.Schema, 0, SeededProject.UnanalysedWordForm, 5,
            false, false, false, [], []);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.UnanalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "sig")
                        { Morphology = morphology }],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
                new SelectionRequest(false, [], [SeededProject.UnanalysedWordForm], false, null)),
            NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var expected = Assert.Single(outcome.Value!.Words).ExpectedAnalysis;
        Assert.Equal(expectedAnalysisId, expected!.StoredAnalysisId);
        Assert.Equal("candidate", expected.StoredAnalysisOpinion);
    }

    [Fact]
    public void PassesComeFromBatchStatisticsForEverySelectedWord()
    {
        using var seeded = NewSeededScratch();
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath,
            "Default", [], [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm])).Succeeded);
        var cachePath = Path.Combine(_managedRootsParent, "attempts-passes.bin");
        WriteStatsCache(cachePath,
            (SeededProject.AnalysedWordForm, 42, 7, 4, 3_000_000L),
            (SeededProject.UnanalysedWordForm, 3, 0, 0, 0L));
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind =>
            kind == AssessmentKind.ParseTime
                ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                    [new(0, SeededProject.AnalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.Analysed, "sig"),
                     new(1, SeededProject.UnanalysedWordForm, 5, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "-")],
                    1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = 200000 })
                : new AssessmentRaw.FileCache(cachePath, BatchInvocationEvidence.DigestFile(cachePath)))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var invoker = NewInvoker();

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm], false, null)),
            NewManagedRoot(), assessor, invoker, null, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var analysed = outcome.Value!.Words.Single(word => word.Word == SeededProject.AnalysedWordForm);
        Assert.Equal(7, analysed.Passes);
        var unanalysed = outcome.Value.Words.Single(word => word.Word == SeededProject.UnanalysedWordForm);
        Assert.Equal(0, unanalysed.Passes);
        var reopened = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
        Assert.Equal(outcome.Value.Words.Select(word => (word.Word, word.Attempts, word.Passes)),
            reopened.Value!.Assessment!.Words.Select(word => (word.Word, word.Attempts, word.Passes)));
        Assert.Empty(invoker.Requests);
    }

    [Fact]
    public void SecondRunReusesTheExistingBaselineRatherThanRecapturing()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();

        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded);
        Assert.False(first.Value!.Baseline.ReusedExistingBytes);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(second.Succeeded);
        Assert.True(second.Value!.Baseline.ReusedExistingBytes);
    }

    // A fresh store records no Apply, so only the project's save time shows the Baseline is old.
    [Fact]
    public void ARunAfterTheProjectWasSavedAgainMeasuresTheSavedProjectNotTheOlderBaseline()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var cache = seeded.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().Save(cache);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.Baseline.ReusedExistingBytes);
        Assert.NotEqual(first.Value.Baseline.Token, second.Value.Baseline.Token);
        Assert.Equal(new DateTimeOffset(File.GetLastWriteTimeUtc(seeded.FwDataPath), TimeSpan.Zero),
            second.Value.Baseline.SourceLastWriteUtc);
    }

    // A restored backup can keep an older save time yet differ from the Baseline.
    [Fact]
    public void ARunAfterAnOlderSavedFileWasRestoredMeasuresTheRestoredProject()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var cache = seeded.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().Save(cache);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(-5).UtcDateTime);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.Baseline.ReusedExistingBytes);
        Assert.NotEqual(first.Value.Baseline.Token, second.Value.Baseline.Token);
    }

    [Fact]
    public void ALaterSaveTimeWithTheSameContentAdvancesTheBaselineSaveTimeAndIsNotRecapturedAgain()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var touched = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        var after = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.True(touched.Succeeded, touched.Refusal?.Message);
        Assert.Equal(first.Value.Baseline.Token.SemanticIdentity, touched.Value!.Baseline.Token.SemanticIdentity);
        Assert.Equal(new DateTimeOffset(File.GetLastWriteTimeUtc(seeded.FwDataPath), TimeSpan.Zero),
            touched.Value.Baseline.SourceLastWriteUtc);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.True(after.Value!.Baseline.ReusedExistingBytes);
        Assert.Equal(touched.Value.Baseline.SourceLastWriteUtc, after.Value.Baseline.SourceLastWriteUtc);
    }

    [Fact]
    public void ACaptureRefusalOnAnIncompleteSavedFileIsPassedThrough()
    {
        using var seeded = NewSeededScratch();
        var managedRoot = NewManagedRoot();
        var invoker = NewInvoker();
        var first = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var whole = File.ReadAllText(seeded.FwDataPath);
        File.WriteAllText(seeded.FwDataPath, whole[..(whole.Length / 2)]);
        File.SetLastWriteTimeUtc(seeded.FwDataPath, first.Value!.Baseline.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

        var second = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), managedRoot, NewAssessor(), invoker,
            onProgress: null, CancellationToken.None);

        Assert.False(second.Succeeded);
        Assert.Equal("baseline.source-incomplete", second.Refusal!.Code);
    }

    [Fact]
    public void ExplicitReparseRecordsItsRootAndRejectsWordsOutsideIt()
    {
        using var seeded = NewSeededScratch();
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath,
            "Default", [seeded.Seeded.TextId], [])).Succeeded);
        var managedRoot = NewManagedRoot();
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, rawForScope: (scope, _, kind) =>
            kind == AssessmentKind.ParseTime ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new SIL.Motif.Host.Parser.WordAnalysis(index, word, 1,
                    SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")).ToArray(), 1000, seeded.FwDataPath, []))
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var initial = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), managedRoot,
            assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var rootId = initial.Value!.Measurements.Single(item => item.Kind == AssessmentKinds.ParseTime).AssessmentId;

        var rerun = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], [SeededProject.AnalysedWordForm], false, null),
            ReplaceAssessmentId: rootId), managedRoot, assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(rerun.Succeeded, rerun.Refusal?.Message);
        var rerunId = rerun.Value!.Measurements.Single(item => item.Kind == AssessmentKinds.ParseTime).AssessmentId;
        Assert.Equal(rootId, OpenRepository(seeded.FwDataPath).Get(rerunId).ReplacesAssessmentId);
        var reopened = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
        Assert.Equal(rerunId, reopened.Value!.EffectiveWords.Single(word =>
            word.Word == SeededProject.AnalysedWordForm).Origin!.AssessmentId);
        Assert.Equal(rootId, reopened.Value.EffectiveWords.Single(word =>
            word.Word == SeededProject.UnanalysedWordForm).Origin!.AssessmentId);
        Assert.All(reopened.Value.Assessment!.Words, word => Assert.NotNull(word.OccurrenceCount));

        var outside = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(false, [], ["outside-the-original-run"], false, null),
            ReplaceAssessmentId: rootId), managedRoot, assessor, NewInvoker(), null, CancellationToken.None);
        Assert.False(outside.Succeeded);
        Assert.Equal("assess.invalid-replacement", outside.Refusal!.Code);
    }

    private FakeAssessor NewNoAnalysisAssessor(string fwDataPath) =>
        new("fake-assessor", CollectedKinds, rawForScope: (scope, _, kind) =>
            kind == AssessmentKind.ParseTime ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new SIL.Motif.Host.Parser.WordAnalysis(index, word, 1,
                    SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")).ToArray(), 1000, fwDataPath, []))
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };

    [Fact]
    public void ADefaultSelectionThatExcludesTextsMeasuresTheOthersAndNamesTheExcludedOnes()
    {
        using var seeded = NewSeededScratch();
        var other = Guid.NewGuid();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [other] });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        Assert.Equal([other], saved.Value!.Selection!.ExcludedTextIds);
        Assert.Empty(saved.Value.Selection.TextIds);
        var shown = SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(seeded.FwDataPath));
        Assert.Equal([other], shown.Value!.Selection!.ExcludedTextIds);

        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, rawForScope: (scope, _, kind) =>
            kind == AssessmentKind.ParseTime ? new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new SIL.Motif.Host.Parser.WordAnalysis(index, word, 1,
                    SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")).ToArray(), 1000, seeded.FwDataPath, []))
                : new AssessmentRaw.WordMeasurements([]))
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        var run = AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(),
            assessor, NewInvoker(), null, CancellationToken.None);

        Assert.True(run.Succeeded, run.Refusal?.Message);
        var words = run.Value!.Measurements.Single(item => item.Kind == AssessmentKinds.ParseTime);
        Assert.Contains(other.ToString("D"), run.Value!.Population!.Source, StringComparison.Ordinal);
        Assert.Contains("excluding 1 Text", run.Value.Population!.Source, StringComparison.Ordinal);
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.True(evidence.Succeeded, evidence.Refusal?.Message);
        Assert.Equal([seeded.Seeded.TextId], evidence.Value!.Selection!.ChosenTextIds);
        Assert.True(evidence.Value.Selection.TextCount > 0);
        Assert.NotNull(words);
    }

    [Fact]
    public void ExcludingTheOnlyTextLeavesNothingToMeasureAndExclusionBeatsInclusion()
    {
        using var seeded = NewSeededScratch();
        var textId = seeded.Seeded.TextId;
        var baseline = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(true, [], [], false, null)), NewManagedRoot(), NewNoAnalysisAssessor(seeded.FwDataPath),
            NewInvoker(), null, CancellationToken.None);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);

        var onlyExcluded = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [textId] });
        Assert.True(onlyExcluded.Succeeded, onlyExcluded.Refusal?.Message);
        var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(seeded.FwDataPath);
        Assert.Equal("selection.empty", evidence.Refusal?.Code);

        var both = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Both", [textId], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [textId] });
        Assert.False(both.Succeeded);
        Assert.Equal("selection.empty", both.Refusal!.Code);

        var cleared = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [textId], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), onlyExcluded.Value!.Selection!.Revision) { ExcludedTextIds = [] });
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Empty(cleared.Value!.Selection!.ExcludedTextIds);
    }

    [Fact]
    public void ExcludingAGuidThatIsNotATextIsRefusedAndNamesTextsList()
    {
        using var seeded = NewSeededScratch();
        var assessor = NewNoAnalysisAssessor(seeded.FwDataPath);
        var baseline = AssessCommand.Run(new AssessRequest(seeded.FwDataPath,
            new SelectionRequest(true, [], [], false, null)), NewManagedRoot(), assessor, NewInvoker(), null, CancellationToken.None);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var notText = Guid.NewGuid();

        var refused = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(seeded.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [notText] });

        Assert.False(refused.Succeeded);
        Assert.Equal("selection.excluded-not-text", refused.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, refused.Refusal.Reason);
        Assert.Contains(notText.ToString("D"), refused.Refusal.Message, StringComparison.Ordinal);
        var next = SIL.Motif.Contract.Commands.RefusalCatalog.Specs[refused.Refusal.Code].StepFor(refused.Refusal.Facts);
        Assert.Equal("texts list", next!.Command);
    }

    [Fact]
    public void CancellationWhileTheAssessorIsRunningRecordsNoAssessments()
    {
        using var seeded = NewSeededScratch();
        var cancellingAssessor = new FakeAssessor(
            "cancelling", CollectedKinds, _ => throw new OperationCanceledException());

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), cancellingAssessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assessment.cancelled", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal.Reason);

        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void CancellingDefaultSelectionAtCompletionDoesNotRetainTheInvocation()
    {
        using var seeded = NewSeededScratch();
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [], [SeededProject.AnalysedWordForm], 1000, ParserWorkLimit.Default));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        using var cancellation = new CancellationTokenSource();
        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, null), NewManagedRoot(), NewAssessor(), NewInvoker(),
            progress =>
            {
                if (progress.Stage == AssessmentStage.Complete) cancellation.Cancel();
            }, cancellation.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assessment.cancelled", outcome.Refusal!.Code);
        using var database = OpenDatabase(seeded.FwDataPath);
        var project = new ProjectLocator(
            Path.GetFullPath(seeded.FwDataPath), Path.GetFileNameWithoutExtension(seeded.FwDataPath));
        Assert.Empty(new RetainedInvocationRepository(database).List(ProjectWorkspaceKey.Compute(project)));
        Assert.Empty(new AssessmentRepository(database).ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(new AssessmentRepository(database).ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void AnEmptySelectionIsRefusedAndRecordsNoAssessments()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var noSources = new SelectionRequest(false, [], [], false, null);

        var outcome = AssessCommand.Run(
            new AssessRequest(fwDataPath, noSources), NewManagedRoot(), NewAssessor(), NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.empty", outcome.Refusal!.Code);

        var repository = OpenRepository(fwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void ProgressReportsCommandStagesWhenTheAssessorDoesNotStreamWords()
    {
        using var seeded = NewSeededScratch();
        var stages = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), NewAssessor(), NewInvoker(),
            stages.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(
            new[]
            {
                AssessmentStage.Capturing,
                AssessmentStage.SelectingWords,
                AssessmentStage.Parsing,
                AssessmentStage.ReadingStatistics,
                AssessmentStage.Finalizing,
                AssessmentStage.Complete,
            },
            stages.Select(stage => stage.Stage));
        var parsing = Assert.Single(stages, stage => stage.Stage == AssessmentStage.Parsing);
        Assert.Equal(2, parsing.Total);
    }

    [Fact]
    public void FinalizingProgressCountsWordsBetweenStatisticsAndComplete()
    {
        using var seeded = NewSeededScratch();
        var stages = new List<AssessmentProgress>();

        var outcome = AssessTwoWords(seeded, stages.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var finalizing = stages.Where(stage => stage.Stage == AssessmentStage.Finalizing).ToArray();
        Assert.NotEmpty(finalizing);
        Assert.All(finalizing, stage => Assert.Equal(2, stage.Total));
        Assert.Equal(0, finalizing[0].Completed);
        Assert.Equal(2, finalizing[^1].Completed);
        Assert.Equal("Preparing results: 2 of 2 words", finalizing[^1].Message);
        Assert.Equal(finalizing.Select(stage => stage.Completed).Order(), finalizing.Select(stage => stage.Completed));
        var order = stages.Select(stage => stage.Stage).ToList();
        Assert.True(order.IndexOf(AssessmentStage.ReadingStatistics) < order.IndexOf(AssessmentStage.Finalizing));
        Assert.True(order.LastIndexOf(AssessmentStage.Finalizing) < order.IndexOf(AssessmentStage.Complete));
    }

    [Fact]
    public void CancellingDuringFinalizingReturnsCancelledAndStoresNothing()
    {
        using var seeded = NewSeededScratch();
        using var cancellation = new CancellationTokenSource();

        var outcome = AssessTwoWords(seeded, progress =>
        {
            if (progress.Stage == AssessmentStage.Finalizing && progress.Completed >= 1) cancellation.Cancel();
        }, cancellation.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assessment.cancelled", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal.Reason);
        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void ObjectTimingsKeepCostliestWordsAndTheSummarySaysSo()
    {
        using var seeded = NewSeededScratch();
        AssessCommand.ObjectTimingRowCapForTests.Value = 1;
        try
        {
            var outcome = AssessTwoWords(seeded, null, CancellationToken.None);

            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Contains("2 object timing rows", outcome.Value!.SummaryMarkdown, StringComparison.Ordinal);
            Assert.Contains("Object timing detail kept for the 1 costliest words", outcome.Value.SummaryMarkdown,
                StringComparison.Ordinal);
            var parse = outcome.Value.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
                .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind());
            Assert.Equal(SeededProject.AnalysedWordForm, Assert.Single(parse.ObjectTimings).Word);
        }
        finally
        {
            AssessCommand.ObjectTimingRowCapForTests.Value = null;
        }
    }

    [Fact]
    public void ADefaultRunWhoseEstimatedTimingRowsExceedTheBudgetSkipsObjectTimingAndSaysSo()
    {
        using var seeded = NewSeededScratch();
        ObjectTimingPreflight.RowBudgetForTests.Value = 1;
        try
        {
            var outcome = AssessTwoWords(seeded, null, CancellationToken.None);

            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            var response = outcome.Value!;
            var note = response.ObjectTimingNote!;
            Assert.Equal(ObjectTimingNote.Skipped, note.State);
            Assert.Equal(1, note.RowBudget);
            Assert.True(note.EstimatedRows >= 2);
            Assert.StartsWith("Per-object timing was skipped: about ", note.Message, StringComparison.Ordinal);
            Assert.Contains(note.Message, response.SummaryMarkdown, StringComparison.Ordinal);
            Assert.DoesNotContain(response.Measurements, item => item.Kind == AssessmentKind.ObjectTiming.ToStoredKind());
            var parse = response.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
                .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind());
            Assert.Empty(parse.ObjectTimings);
            Assert.Equal(note.EstimatedRows, parse.TimingEvidence!.SkippedEstimatedRows);
            Assert.True(parse.TimingEvidence.StatisticsUnavailable);
            Assert.Equal(2, parse.Words!.Count);
        }
        finally
        {
            ObjectTimingPreflight.RowBudgetForTests.Value = null;
        }
    }

    [Fact]
    public void AnExplicitRequestCollectSkipsThePreflightAndTheDetailStaysBounded()
    {
        using var seeded = NewSeededScratch();
        ObjectTimingPreflight.RowBudgetForTests.Value = 1;
        try
        {
            var outcome = AssessTwoWords(seeded, null, CancellationToken.None, collect: ["ParseTime", "ObjectTiming"]);

            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Contains(outcome.Value!.Measurements, item => item.Kind == AssessmentKind.ObjectTiming.ToStoredKind());
            Assert.Equal(ObjectTimingNote.Truncated, outcome.Value.ObjectTimingNote!.State);
        }
        finally
        {
            ObjectTimingPreflight.RowBudgetForTests.Value = null;
        }
    }

    [Fact]
    public void ARequestCollectWithAnUnknownNameIsRefused()
    {
        using var seeded = NewSeededScratch();

        var outcome = AssessTwoWords(seeded, null, CancellationToken.None, collect: ["ParseTime", "Bogus"]);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.unsupported-kind", outcome.Refusal!.Code);
    }

    [Fact]
    public void AnEmptyRequestCollectIsRefusedRatherThanTreatedAsTheDefault()
    {
        using var seeded = NewSeededScratch();

        var outcome = AssessTwoWords(seeded, null, CancellationToken.None, collect: []);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.collect-empty", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, outcome.Refusal.Reason);
    }

    [Theory]
    [InlineData("ObjectTiming", "ParseTime", "ParseTime")]
    [InlineData("ParseTime", "ParseTime,ObjectTiming", "ParseTime,ObjectTiming")]
    public void ARequestCollectOverridesTheProjectScopesCollect(string toml, string requested, string expected)
    {
        using var seeded = NewSeededScratch();
        var configured = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
                SIL.Motif.Host.Config.AssessmentScopeConfiguration.DefaultName, "all", "pangloss", toml.Split(','),
                TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 500000)],
            gateOnRegression: false, purgeOnApply: true);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(configured));

        var outcome = AssessTwoWords(seeded, null, CancellationToken.None, collect: requested.Split(','));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var kinds = outcome.Value!.Measurements.Select(item => item.Kind).ToHashSet();
        Assert.Equal(expected.Contains("ObjectTiming"), kinds.Contains(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    [Fact]
    public void AnExplicitCollectOfObjectTimingIsNotSkippedByThePreflight()
    {
        using var seeded = NewSeededScratch();
        var configured = new SIL.Motif.Host.Config.ProjectConfiguration(
            [new SIL.Motif.Host.Config.AssessmentScopeConfiguration(
                SIL.Motif.Host.Config.AssessmentScopeConfiguration.DefaultName, "all", "pangloss", ["ObjectTiming"],
                TimeSpan.FromMilliseconds(2500), perWordParserWorkLimit: 500000)],
            gateOnRegression: false, purgeOnApply: true);
        File.WriteAllText(Path.ChangeExtension(seeded.FwDataPath, ".motif.toml"),
            SIL.Motif.Host.Config.ProjectConfigurationFile.Render(configured));
        ObjectTimingPreflight.RowBudgetForTests.Value = 1;
        try
        {
            var outcome = AssessTwoWords(seeded, null, CancellationToken.None);

            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Contains(outcome.Value!.Measurements, item => item.Kind == AssessmentKind.ObjectTiming.ToStoredKind());
            // Bounded by the same budget: one of the two rows fits, and the result says the detail was cut.
            var note = outcome.Value.ObjectTimingNote!;
            Assert.Equal(ObjectTimingNote.Truncated, note.State);
            Assert.Equal(2, note.TotalRows);
            Assert.Equal(1, note.KeptRows);
            Assert.Contains(note.Message, outcome.Value.SummaryMarkdown, StringComparison.Ordinal);
            var parse = outcome.Value.AssessmentIds.Select(OpenRepository(seeded.FwDataPath).Get)
                .Single(record => record.Kind == AssessmentKind.ParseTime.ToStoredKind());
            Assert.Single(parse.ObjectTimings);
            Assert.True(parse.TimingEvidence!.DetailTruncatedByRows);
            Assert.Equal(1, parse.TimingEvidence.DetailRowBudget);
        }
        finally
        {
            ObjectTimingPreflight.RowBudgetForTests.Value = null;
        }
    }

    [Fact]
    public void ProgressForwardsTheAssessorWordAndLimitDetails()
    {
        using var seeded = NewSeededScratch();
        var stopped = new StoppedParseWord("motifa", "CAP", 54000);
        var slowest = new ParseWordTiming("motifa", 54000);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds)
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
                _managedRootsParent, scope, candidate),
            EmitProgress = publish => publish(new TrialWordProgress(1, 2, "motifb")
            {
                StoppedWords = [stopped],
                SlowestWord = slowest,
            }),
        };
        var stages = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms, PerWordLimitMs: 700), NewManagedRoot(), assessor,
            NewInvoker(), stages.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var forwarded = Assert.Single(stages, stage => stage.Stage == AssessmentStage.Parsing && stage.CurrentWord == "motifb");
        Assert.Equal(1, forwarded.Completed);
        Assert.Equal(2, forwarded.Total);
        Assert.Equal(700, forwarded.PerWordLimitMs);
        Assert.Equal([stopped], forwarded.StoppedWords);
        Assert.Equal(slowest, forwarded.SlowestWord);
    }

    [Fact]
    public void ProgressReportsParserCapacityWaitAndEndWithTheLatestWordCounts()
    {
        using var seeded = NewSeededScratch();
        var assessor = new LazyPanGlossAssessor(() => new AdmissionWaitAssessor(NewAssessor()));
        var progress = new List<AssessmentProgress>();

        var outcome = AssessCommand.Run(new AssessRequest(seeded.FwDataPath, AllWordforms,
                PerWordLimitMs: 700), NewManagedRoot(), assessor, NewInvoker(), progress.Add, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var wait = Assert.Single(progress, item => item.Message == "Waiting for parser capacity.");
        var end = Assert.Single(progress, item => item.Message == "Parser capacity wait ended.");
        Assert.Equal(AssessmentStage.Parsing, wait.Stage);
        Assert.Equal((0, 2, null), (wait.Completed, wait.Total, wait.CurrentWord));
        Assert.Equal(700, wait.PerWordLimitMs);
        Assert.Equal(AssessmentStage.Parsing, end.Stage);
        Assert.Equal((wait.Completed, wait.Total, wait.CurrentWord),
            (end.Completed, end.Total, end.CurrentWord));
    }

    // The parser existing is not the parser working: a subcommand it lacks must refuse, not kill the app.
    [Fact]
    public void AParserThatFailsOnceRunningIsRefusedRatherThanEscapingAsAnException()
    {
        using var seeded = NewSeededScratch();
        var failingAssessor = new FakeAssessor(
            "unavailable-at-run", CollectedKinds,
            _ => throw new AssessorUnavailableException("unavailable-at-run", "pangloss assess exited 1"));

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            failingAssessor, NewInvoker(), onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains("pangloss assess exited 1", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AParserStoppedForMemoryIsRefusedAsOutOfMemoryWithTheLimitPeakAndSetting()
    {
        using var seeded = NewSeededScratch();
        var kill = new SIL.Motif.Host.PanGloss.PanGlossMemoryKill(12UL << 30, 13UL << 30);
        var assessor = new FakeAssessor("memory-hungry", CollectedKinds,
            _ => throw new AssessorUnavailableException("memory-hungry", kill.Describe()) { MemoryKill = kill });

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), assessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        var refusal = outcome.Refusal!;
        Assert.Equal("assess.out-of-memory", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("12 GiB", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("13 GiB", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("MOTIF_PARSER_MEMORY_LIMIT", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(seeded.FwDataPath, refusal.Facts!["projectPath"]);
        Assert.Equal((12UL << 30).ToString(System.Globalization.CultureInfo.InvariantCulture), refusal.Facts["limitBytes"]);
        Assert.Equal((13UL << 30).ToString(System.Globalization.CultureInfo.InvariantCulture), refusal.Facts["peakBytes"]);
        Assert.Equal("MOTIF_PARSER_MEMORY_LIMIT", refusal.Facts["setting"]);
    }

    [Fact]
    public void AnOutOfMemoryDuringAssessIsRefusedAsAssessOutOfMemoryNamingTheWorkaround_AndRecordsNothing()
    {
        using var seeded = NewSeededScratch();
        var assessor = new FakeAssessor("memory-hungry", CollectedKinds,
            _ => throw new OutOfMemoryException("Insufficient memory to continue the execution of the program."));

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), assessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        var refusal = outcome.Refusal!;
        Assert.Equal("assess.out-of-memory", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("ObjectTiming", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("fewer words", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(seeded.FwDataPath, refusal.Facts!["projectPath"]);
        Assert.Empty(OpenRepository(seeded.FwDataPath).ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
    }

    [Fact]
    public void AnAssessorThatCouldNotRunItsParser_IsRefusedAsParserUnavailable_AndRecordsNothing()
    {
        using var seeded = NewSeededScratch();
        var unavailableAssessor = new FakeAssessor("fake-assessor", CollectedKinds,
            _ => throw new AssessorUnavailableException("fake-assessor", "no pangloss here"));

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), unavailableAssessor, NewInvoker(),
            onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains("no pangloss here", outcome.Refusal.Message, StringComparison.Ordinal);

        var repository = OpenRepository(seeded.FwDataPath);
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
        Assert.Empty(repository.ListBaselineAssessments(AssessmentKind.ObjectTiming.ToStoredKind()));
    }

    // A mistyped path must report the missing project, not any collaborator this run would otherwise use.
    [Fact]
    public void AMissingProjectIsRefusedBeforeTheParserIsEvenBuilt()
    {
        var mustNotRun = new LazyPanGlossAssessor(
            () => throw new InvalidOperationException("A refused request must never build the Assessor."));
        var unreachableInvoker = new FakeInvoker
        {
            Respond = _ => throw new InvalidOperationException("A refused request must never reach the invoker."),
        };

        var outcome = AssessCommand.Run(
            new AssessRequest(Path.Combine(_managedRootsParent, "absent.fwdata"), AllWordforms), NewManagedRoot(),
            mustNotRun, unreachableInvoker, onProgress: null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("project.not-found", outcome.Refusal!.Code);
    }

    [Fact]
    public void ParserDiscoveryFailureIsRefusedThroughTheLazyAssessor()
    {
        using var seeded = NewSeededScratch();
        var assessor = new LazyPanGlossAssessor(() =>
            throw new SIL.Motif.Host.Parser.ParserUnavailableException("parser absent"));
        var stages = new List<AssessmentStage>();

        var outcome = AssessCommand.Run(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(), assessor, NewInvoker(),
            progress => stages.Add(progress.Stage), CancellationToken.None);

        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Contains("parser absent", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AssessmentStage.Parsing, stages);
        Assert.Empty(OpenRepository(seeded.FwDataPath).ListBaselineAssessments(AssessmentKind.ParseTime.ToStoredKind()));
    }

    [Fact]
    public void AnAssessmentWithNoParserRefusesBeforeReportingCaptureProgress()
    {
        using var seeded = NewSeededScratch();
        var stages = new List<AssessmentStage>();

        var outcome = AssessCommand.Assess(
            new AssessRequest(seeded.FwDataPath, AllWordforms), NewManagedRoot(),
            parserPath: null, progress => stages.Add(progress.Stage), CancellationToken.None);

        Assert.Equal("assess.parser-unavailable", outcome.Refusal!.Code);
        Assert.Empty(stages);
    }

    private static readonly IReadOnlyList<AssessmentKind> CollectedKinds =
        [AssessmentKind.ParseTime, AssessmentKind.ObjectTiming];

    private FakeAssessor NewAssessor() => new("fake-assessor", CollectedKinds)
    {
        CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(
            _managedRootsParent, scope, candidate),
    };

    private sealed class AdmissionWaitAssessor(IAssessor inner) : IAssessor
    {
        public string Name => inner.Name;
        public IReadOnlyList<AssessmentKind> SupportedKinds => inner.SupportedKinds;

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, CancellationToken cancellationToken) =>
            inner.ProduceAsync(scope, exportedCandidate, cancellationToken);

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, Action<TrialWordProgress> onProgress, CancellationToken cancellationToken) =>
            inner.ProduceAsync(scope, exportedCandidate, onProgress, cancellationToken);

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(AssessmentScope scope,
            string exportedCandidate, Action<TrialWordProgress> onProgress, Action<bool>? onAdmissionWait,
            CancellationToken cancellationToken)
        {
            onAdmissionWait?.Invoke(true);
            try { return inner.ProduceAsync(scope, exportedCandidate, onProgress, cancellationToken); }
            finally { onAdmissionWait?.Invoke(false); }
        }
    }

    // Answers every stats request with fixed rows; no test here asserts on the summary's content.
    private static FakeInvoker NewInvoker() => new()
    {
        Respond = _ => new PanGlossOutcome.Completed("fake stats", string.Empty, TimeSpan.Zero),
    };

    // Assesses the seeded Text's two words with the analysed one timed under the stats cache's one object.
    private SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse> AssessForUses(SeededScratch seeded,
        string objectKind = "morph_rule", string objectKey = "mrule#0:Verb template")
    {
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], [])).Succeeded);
        var cachePath = Path.Combine(_managedRootsParent, "uses-stats.sqlite");
        WriteStatsCache(cachePath, objectKind, objectKey,
            (SeededProject.AnalysedWordForm, 4, 0, 2, 2_000_000L),
            (SeededProject.UnanalysedWordForm, 3, 0, 0, 0L));
        var cacheDigest = BatchInvocationEvidence.DigestFile(cachePath);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 9, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none"),
                 new(1, SeededProject.UnanalysedWordForm, 15, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            AssessmentKind.ObjectTiming => new AssessmentRaw.FileCache(cachePath, cacheDigest),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        return AssessCommand.Run(new AssessRequest(seeded.FwDataPath), NewManagedRoot(), assessor,
            new FakeInvoker(), null, CancellationToken.None);
    }

    // Assesses the seeded Text's two words, each with one timed object, so Finalizing has two words to count.
    private SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse> AssessTwoWords(
        SeededScratch seeded, Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken,
        IReadOnlyList<string>? collect = null)
    {
        Assert.True(SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            seeded.FwDataPath, "Default", [seeded.Seeded.TextId], [])).Succeeded);
        var cachePath = Path.Combine(_managedRootsParent, "two-words-stats.sqlite");
        WriteStatsCache(cachePath,
            (SeededProject.AnalysedWordForm, 4, 0, 2, 2_000_000L),
            (SeededProject.UnanalysedWordForm, 3, 0, 1, 1_000_000L));
        var cacheDigest = BatchInvocationEvidence.DigestFile(cachePath);
        var assessor = new FakeAssessor("fake-assessor", CollectedKinds, kind => kind switch
        {
            AssessmentKind.ParseTime => new AssessmentRaw.Batch(new SIL.Motif.Host.Parser.BatchAnalysis(
                [new(0, SeededProject.AnalysedWordForm, 9, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none"),
                 new(1, SeededProject.UnanalysedWordForm, 15, SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, "none")],
                1000, seeded.FwDataPath, []) { PerWordParserWorkLimit = ParserWorkLimit.Default }),
            AssessmentKind.ObjectTiming => new AssessmentRaw.FileCache(cachePath, cacheDigest),
            _ => new AssessmentRaw.WordMeasurements([]),
        })
        {
            CaptureEvidence = (scope, candidate) => FakeAssessmentEvidence.Capture(_managedRootsParent, scope, candidate),
        };
        return AssessCommand.Run(new AssessRequest(seeded.FwDataPath, Collect: collect), NewManagedRoot(), assessor,
            new FakeInvoker(), onProgress, cancellationToken);
    }

    private static void WriteStatsCache(string path,
        params (string Word, int Attempts, int Passes, int ObjectAttempts, long SelfTimeNs)[] words) =>
        WriteStatsCache(path, 0L, words);

    private static void WriteStatsCacheWithWork(string path,
        params (string Word, int Attempts, int Passes, long ParserWork, long ElapsedNs)[] words)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE cache_identity (cache_id INTEGER PRIMARY KEY, schema_version INTEGER NOT NULL);
                CREATE TABLE run (counter_semantics INTEGER NOT NULL);
                INSERT INTO run VALUES (8);
                INSERT INTO cache_identity VALUES (1, 13);
                CREATE TABLE word (word_id INTEGER PRIMARY KEY, form TEXT NOT NULL, elapsed_ns INTEGER NOT NULL,
                    attempts INTEGER NOT NULL, passes INTEGER NOT NULL, work INTEGER);
                CREATE TABLE object (object_id INTEGER PRIMARY KEY, key TEXT NOT NULL, kind TEXT NOT NULL,
                    label TEXT NOT NULL, identity_quality TEXT NOT NULL);
                CREATE TABLE fact (word_id INTEGER NOT NULL, object_id INTEGER NOT NULL,
                    direction TEXT NOT NULL, attempts INTEGER NOT NULL, self_time_ns INTEGER NOT NULL, work_steps INTEGER);
                """;
            command.ExecuteNonQuery();
        }
        foreach (var (word, attempts, passes, parserWork, elapsedNs) in words)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO word (form, elapsed_ns, attempts, passes, work)
                VALUES ($form, $elapsedNs, $attempts, $passes, $parserWork);
                """;
            insert.Parameters.AddWithValue("$form", word);
            insert.Parameters.AddWithValue("$elapsedNs", elapsedNs);
            insert.Parameters.AddWithValue("$attempts", attempts);
            insert.Parameters.AddWithValue("$passes", passes);
            insert.Parameters.AddWithValue("$parserWork", parserWork);
            insert.ExecuteNonQuery();
        }
    }

    private static void WriteStatsCache(string path,
        params (string Word, int Attempts, int Passes, int ObjectAttempts, long SelfTimeNs, long ElapsedNs)[] words)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE cache_identity (cache_id INTEGER PRIMARY KEY, schema_version INTEGER NOT NULL);
            CREATE TABLE run (counter_semantics INTEGER NOT NULL);
            INSERT INTO run VALUES (8);
            INSERT INTO cache_identity VALUES (1, 13);
            CREATE TABLE word (
                word_id INTEGER PRIMARY KEY, form TEXT NOT NULL, elapsed_ns INTEGER NOT NULL,
                attempts INTEGER NOT NULL, passes INTEGER NOT NULL, work INTEGER, capped INTEGER NOT NULL,
                timed_out INTEGER NOT NULL, invalid_shape INTEGER NOT NULL);
            CREATE TABLE object (object_id INTEGER PRIMARY KEY, key TEXT NOT NULL, kind TEXT NOT NULL,
                label TEXT NOT NULL, identity_quality TEXT NOT NULL);
            CREATE TABLE fact (word_id INTEGER NOT NULL, object_id INTEGER NOT NULL,
                direction TEXT NOT NULL, attempts INTEGER NOT NULL, self_time_ns INTEGER NOT NULL, work_steps INTEGER);
            INSERT INTO object VALUES (1, 'mrule#0:Verb template', 'morph_rule', 'Verb template', 'structural');
            """;
        command.ExecuteNonQuery();
        foreach (var (word, attempts, passes, objectAttempts, selfTimeNs, elapsedNs) in words)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO word (form, elapsed_ns, attempts, passes, capped, timed_out, invalid_shape)
                VALUES ($form, $elapsedNs, $attempts, $passes, 0, 0, 0);
                """;
            insert.Parameters.AddWithValue("$form", word);
            insert.Parameters.AddWithValue("$elapsedNs", elapsedNs);
            insert.Parameters.AddWithValue("$attempts", attempts);
            insert.Parameters.AddWithValue("$passes", passes);
            insert.ExecuteNonQuery();
            if (objectAttempts == 0 && selfTimeNs == 0) continue;
            using var fact = connection.CreateCommand();
            fact.CommandText = """
                INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns)
                SELECT word_id, 1, 'analysis', $attempts, $self_time_ns FROM word WHERE form = $form;
                """;
            fact.Parameters.AddWithValue("$form", word);
            fact.Parameters.AddWithValue("$attempts", objectAttempts);
            fact.Parameters.AddWithValue("$self_time_ns", selfTimeNs);
            fact.ExecuteNonQuery();
        }
    }

    private static void WriteStatsCache(string path, string objectKind, string objectKey,
        params (string Word, int Attempts, int Passes, int ObjectAttempts, long SelfTimeNs)[] words)
    {
        WriteStatsCache(path, 0L, words);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE object SET kind = $kind, key = $key, " +
            "identity_quality = CASE WHEN $kind = 'lex_entry' THEN 'authored' ELSE identity_quality END";
        command.Parameters.AddWithValue("$kind", objectKind);
        command.Parameters.AddWithValue("$key", objectKey);
        command.ExecuteNonQuery();
    }

    private static void WriteStatsCache(string path, long elapsedNs,
        params (string Word, int Attempts, int Passes, int ObjectAttempts, long SelfTimeNs)[] words) =>
        WriteStatsCache(path, words.Select(word =>
            (word.Word, word.Attempts, word.Passes, word.ObjectAttempts, word.SelfTimeNs, elapsedNs)).ToArray());

    // SeedText's wordforms must be saved to disk for AssessCommand's own scratch load to see them.
    private SeededScratch NewSeededScratch()
    {
        var cache = _pristine.NewScratch();
        var text = SeededProject.SeedText(cache, _pristine.Seed);
        new FwDataProjectLoader().Save(cache);
        return new SeededScratch(cache, text);
    }

    private sealed class SeededScratch(LcmCache cache, SeededText seeded) : IDisposable
    {
        public string FwDataPath => cache.ProjectId.Path;
        public SeededText Seeded => seeded;
        public LcmCache Cache => cache;

        public void Dispose() => cache.Dispose();
    }

    internal static IAssessmentRepository OpenRepository(string fwDataPath)
    {
        var database = OpenDatabase(fwDataPath);
        return new AssessmentRepository(database);
    }

    private static MotifDatabase OpenDatabase(string fwDataPath)
    {
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        return MotifDatabase.OpenOwned(databasePath, project, MotifSchema.CurrentSchema, new Version(1, 0));
    }

    internal string NewManagedRoot()
    {
        var root = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
