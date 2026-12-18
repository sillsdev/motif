using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins <c>trace --proposal</c>: the word is traced on the grammar after the Proposal, and says so.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class WordTraceProposalAfterTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Marker = "zyxqword";
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.WordTraceProposalAfterTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Answers by the grammar file it is given, with or without the Proposal's text.</summary>
    private sealed class GrammarReadingTracer : IPanGlossTracer
    {
        public List<string> Grammars { get; } = [];

        public Task<PanGlossTraceOutcome> TraceAsync(string grammarPath, string word, CancellationToken cancellationToken,
            TimeSpan? timeout = null)
        {
            Grammars.Add(grammarPath);
            var after = File.ReadAllText(grammarPath).Contains(Marker, StringComparison.Ordinal);
            var output = TraceEnvelope.Of(after ? "32+AFTER|sag+?d" : "32+BEFORE|sag+?d", null);
            return new PanGlossTracer(new FakeInvoker
            {
                Respond = _ => new PanGlossOutcome.Completed(output, string.Empty, TimeSpan.Zero),
            }).TraceAsync(grammarPath, word, cancellationToken, timeout);
        }
    }

    private (string Path, string ProposalId) ProjectWithAProposalThatAddsAWord()
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        string ws;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        const string draft = "after-word";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Adds a word"), TestActors.Person).Succeeded);
        var input = JsonSerializer.Serialize(new
        {
            title = "After", ws,
            paragraphs = new[] { new { segments = new[] { new { text = Marker + ".", freeTranslation = "t", notes = Array.Empty<string>() } } } },
        });
        var staged = ProposalCommands.ComposeAuthorText(new(path, Version, draft, input), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, draft, "A text that adds a wordform.").Succeeded);
        var finalized = ProposalCommands.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return (path, finalized.Value!.ProposalId);
    }

    [Fact]
    public void AProposalTraceRunsOnTheGrammarAfterTheProposalAndSaysSo()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var tracer = new GrammarReadingTracer();

        var baseline = WordTraceQuery.Query(new WordTraceRequest(path, "sagd"), tracer, CancellationToken.None);
        var after = WordTraceQuery.Query(new WordTraceRequest(path, "sagd", proposalId), tracer, CancellationToken.None);

        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Contains("BEFORE", baseline.Value!.DiagnosticJson);
        Assert.Contains("AFTER", after.Value!.DiagnosticJson);
        Assert.DoesNotContain("BEFORE", after.Value.DiagnosticJson);
        Assert.Null(baseline.Value.Subject);
        Assert.Equal("after Proposal " + proposalId, after.Value.Subject!.TracedAgainst);
        Assert.Contains("scratch build", after.Value.Subject.BuiltFrom, StringComparison.Ordinal);
        Assert.DoesNotContain("Recorded baseline evidence", after.Value.Provenance!.Warning, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("baseline", after.Value.Before!.TracedAgainst);
        Assert.True(File.Exists(tracer.Grammars[^2]), "the build is kept in the after-grammar cache for the next call");
    }

    [Fact]
    public void AProposalThatIsNotInTheStoreRefusesAndShowsNoBaselineEvidence()
    {
        var (path, _) = ProjectWithAProposalThatAddsAWord();
        var tracer = new GrammarReadingTracer();

        var outcome = WordTraceQuery.Query(
            new WordTraceRequest(path, "sagd", "proposal/does-not-exist"), tracer, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Empty(tracer.Grammars);
    }

    [Theory]
    [InlineData(TrialFreshness.Current, null, true)]
    [InlineData(TrialFreshness.ParserChanged, "parser-changed", true)]
    [InlineData(TrialFreshness.ParserChanged, "parser-changed,prerequisite-changed", false)]
    [InlineData(TrialFreshness.ParserChanged, "parser-changed,proposal-changed", false)]
    [InlineData(TrialFreshness.ProposalChanged, "proposal-changed", false)]
    [InlineData(TrialFreshness.BaselineMoved, "baseline-changed", false)]
    [InlineData(TrialFreshness.Historical, "prerequisite-changed", false)]
    [InlineData(TrialFreshness.Unknown, "parser-unavailable", true)]
    [InlineData(TrialFreshness.Unknown, null, true)]
    [InlineData(TrialFreshness.Incomplete, null, false)]
    public void OnlyATrialWhoseEveryStaleReasonIsTheParserSuppliesTheCopy(TrialFreshness freshness, string? reasons, bool usable) =>
        Assert.Equal(usable, ProposalAfterGrammar.TrialCopyDescribesProposal(
            TrialOf(null, freshness, reasons: reasons?.Split(','))));

    private sealed record Facts(string IntentDigest, BaselineToken Baseline, BaselineRecord Current);

    private static Facts ReadFacts(string path, string proposalId)
    {
        var outcome = ProjectStoreCommand.Run<Facts>(path, Version, (database, project) =>
        {
            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
            var current = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project))!;
            return CommandOutcome<Facts>.Success(new Facts(IntentDigest.Compute(proposal), current.Token, current));
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static TrialRecord TrialOf(Facts? facts, TrialFreshness freshness, string? intentDigest = null,
        BaselineToken? baseline = null, string[]? reasons = null) =>
        new("trial-1", "proposal/x", intentDigest ?? facts?.IntentDigest ?? "sha256:none",
            baseline ?? facts?.Baseline ?? new BaselineToken("p", "sha256:" + new string('1', 64), "v", "2026-09-24T10:00:00Z", "sha256:" + new string('2', 64)), null,
            new Dictionary<string, string>(), [], false, null, JobStatus.Completed, DateTimeOffset.UtcNow, freshness)
        { FreshnessReasons = reasons };

    private ProposalAfterGrammar.TrialCopyLookup LookupOf(TrialRecord? trial, bool keepsCopy = true)
    {
        var copy = Path.Combine(_root, "trial-copy", "p.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "trial copy");
        return new(trial, _ => keepsCopy ? copy : null);
    }

    private static CommandOutcome<ProposalAfterGrammar> ResolveWith(string path, string proposalId, Facts facts,
        ProposalAfterGrammar.TrialCopyLookup lookup, CancellationToken token = default)
    {
        return ProjectStoreCommand.Run<ProposalAfterGrammar>(path, Version, (database, located) =>
            ProposalAfterGrammar.Resolve(database, facts.Current, located, proposalId, lookup, token));
    }

    [Fact]
    public void ACurrentTrialCopyIsTheGrammarTraced()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);

        var outcome = ResolveWith(path, proposalId, facts, LookupOf(TrialOf(facts, TrialFreshness.Current)));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var after = outcome.Value!;
        Assert.True(after.IsTrialCopy);
        Assert.EndsWith("p.fwdata", after.FwDataPath, StringComparison.Ordinal);
        Assert.Contains("Trial copy of Trial trial-1", after.BuiltFrom, StringComparison.Ordinal);
    }

    [Fact]
    public void AParserChangeDoesNotHideAChangedPrerequisiteSoTheStaleCopyIsNotUsed()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        var trial = TrialOf(facts, TrialFreshness.ParserChanged, reasons: ["parser-changed", "prerequisite-changed"]);

        var outcome = ResolveWith(path, proposalId, facts, LookupOf(trial));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var after = outcome.Value!;
        Assert.False(after.IsTrialCopy);
        Assert.Contains("prerequisite-changed", after.BuiltFrom, StringComparison.Ordinal);
    }

    [Fact]
    public void GuideCheckAtAProposalDoesNotReuseAStaleTrialCopyAndNamesTheStateItRead()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        var lookup = LookupOf(TrialOf(facts, TrialFreshness.Unknown, intentDigest: "sha256:earlier"));
        var trialCopy = lookup.ProjectFileOf("trial-1")!;

        var outcome = GdrQuery.Check(new GdrCheckRequest(path, Claims: true, At: proposalId, RunBlocks: false), TestActors.Person, null, lookup);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.StartsWith("after Proposal " + proposalId, outcome.Value!.At, StringComparison.Ordinal);
        Assert.Contains("scratch build", outcome.Value.At, StringComparison.Ordinal);
        Assert.Contains("not the Trial copy", outcome.Value.At, StringComparison.Ordinal);
        Assert.DoesNotContain(trialCopy, outcome.Value.At, StringComparison.Ordinal);
    }

    [Fact]
    public void ADraftEditedAfterItsTrialDoesNotUseTheTrialCopy()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);

        var outcome = ResolveWith(path, proposalId, facts,
            LookupOf(TrialOf(facts, TrialFreshness.Unknown, intentDigest: "sha256:earlier")));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var after = outcome.Value!;
        Assert.False(after.IsTrialCopy);
        Assert.Contains("earlier version of the Proposal", after.BuiltFrom, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialThatKeptNoCopyOrRanOnAnEarlierBaselineDoesNotSupplyOne()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        var moved = new BaselineToken(facts.Baseline.ProjectIdentity, "sha256:" + new string('a', 64),
            facts.Baseline.ProjectionVersion, facts.Baseline.CapturedUtc, facts.Baseline.BundleDigest);

        Assert.Contains("kept no copy", ProposalAfterGrammar.WhyNotTrialCopy(
            LookupOf(TrialOf(facts, TrialFreshness.Current), keepsCopy: false), facts.IntentDigest, facts.Baseline)!);
        Assert.Contains("earlier Baseline", ProposalAfterGrammar.WhyNotTrialCopy(
            LookupOf(TrialOf(facts, TrialFreshness.Current, baseline: moved)), facts.IntentDigest, facts.Baseline)!);
        Assert.Null(ProposalAfterGrammar.WhyNotTrialCopy(
            LookupOf(TrialOf(facts, TrialFreshness.Current)), facts.IntentDigest, facts.Baseline));
    }

    private static readonly AfterGrammarCaching Caching = new("parser-a", "build-a");

    private CommandOutcome<ProposalAfterGrammar> Cached(string path, string proposalId, Facts facts, AfterGrammarCaching caching,
        BaselineRecord? current = null) =>
        ProjectStoreCommand.Run<ProposalAfterGrammar>(path, Version, (database, located) =>
            ProposalAfterGrammar.Resolve(database, current ?? facts.Current, located, proposalId,
                LookupOf(null), CancellationToken.None, caching));

    [Fact]
    public void ASecondResolveOfTheSameProposalOnTheSameBaselineReadsTheCachedBuild()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);

        var first = Cached(path, proposalId, facts, Caching);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var firstPath = first.Value!.FwDataPath;
        Assert.False(first.Value.IsCacheHit);
        first.Value.Dispose();
        var builtAt = File.GetLastWriteTimeUtc(firstPath);

        var second = Cached(path, proposalId, facts, Caching);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        using var after = second.Value!;
        Assert.True(after.IsCacheHit);
        Assert.Equal(firstPath, after.FwDataPath);
        Assert.Equal(builtAt, File.GetLastWriteTimeUtc(after.FwDataPath));
        Assert.Contains(Marker, File.ReadAllText(after.FwDataPath), StringComparison.Ordinal);
        Assert.Contains("kept from an earlier call", after.BuiltFrom, StringComparison.Ordinal);
    }

    [Fact]
    public void AChangedBaselineOrParserOrBuildOrProposalMissesTheCache()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        using (var warm = Cached(path, proposalId, facts, Caching).Value!) Assert.False(warm.IsCacheHit);

        var recaptured = facts.Current with
        {
            Token = new BaselineToken(facts.Baseline.ProjectIdentity, facts.Baseline.SemanticSnapshotDigest,
                facts.Baseline.ProjectionVersion, facts.Baseline.CapturedUtc, "sha256:" + new string('9', 64)),
        };
        using (var moved = Cached(path, proposalId, facts, Caching, recaptured).Value!) Assert.False(moved.IsCacheHit);
        using (var parser = Cached(path, proposalId, facts, Caching with { ParserIdentity = "parser-b" }).Value!)
            Assert.False(parser.IsCacheHit);
        using (var build = Cached(path, proposalId, facts, Caching with { BuildIdentity = "build-b" }).Value!)
            Assert.False(build.IsCacheHit);
        using (var same = Cached(path, proposalId, facts, Caching).Value!) Assert.True(same.IsCacheHit);
    }

    [Fact]
    public void AnotherProposalOnTheSameBaselineHasItsOwnEntry()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        const string draft = "second-word";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Adds another word"), TestActors.Person).Succeeded);
        string ws;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var input = JsonSerializer.Serialize(new
        {
            title = "Second", ws,
            paragraphs = new[] { new { segments = new[] { new { text = "another.", freeTranslation = "t", notes = Array.Empty<string>() } } } },
        });
        Assert.True(ProposalCommands.ComposeAuthorText(new(path, Version, draft, input), TestActors.Person).Succeeded);
        Assert.True(DraftRationale.Write(path, Version, draft, "Another text.").Succeeded);
        var second = ProposalCommands.Finalize(new(path, Version, draft));
        Assert.True(second.Succeeded, second.Refusal?.Message);

        using var one = Cached(path, proposalId, facts, Caching).Value!;
        using var two = Cached(path, second.Value!.ProposalId, facts, Caching).Value!;

        Assert.False(two.IsCacheHit);
        Assert.NotEqual(one.FwDataPath, two.FwDataPath);
        Assert.DoesNotContain("another.", File.ReadAllText(one.FwDataPath), StringComparison.Ordinal);
    }

    [Fact]
    public void AJunkKeyFolderLeftByARaceDoesNotMakeResolveHandOutADeletedGrammar()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        var key = AfterGrammarCache.Key(facts.IntentDigest, [], facts.Current.Token, Caching.ParserIdentity, Caching.BuildIdentity);
        string? managed = facts.Current.RootDirectory;
        while (managed is not null && Path.GetFileName(managed) != "baselines") managed = Path.GetDirectoryName(managed);
        var users = Path.Combine(Path.GetDirectoryName(managed)!, AfterGrammarCache.FolderName, key, ".users");
        Directory.CreateDirectory(users);
        File.WriteAllBytes(Path.Combine(users, "x"), []);

        var resolved = Cached(path, proposalId, facts, Caching);

        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        using var after = resolved.Value!;
        Assert.True(File.Exists(after.FwDataPath));
        using var again = Cached(path, proposalId, facts, Caching).Value!;
        Assert.True(again.IsCacheHit);
    }

    [Fact]
    public void ACancelledResolveLeavesNoScratchCopyBehind()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var facts = ReadFacts(path, proposalId);
        var root = MachineScope.Scratch("SIL.Motif.TraceAfter");
        var before = Directory.Exists(root) ? Directory.GetDirectories(root).Length : 0;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ResolveWith(path, proposalId, facts, LookupOf(null), cancelled.Token));

        Assert.Equal(before, Directory.Exists(root) ? Directory.GetDirectories(root).Length : 0);
    }

    [Fact]
    public void ACancelledTokenStopsTheDryRunBeforeItAppliesAnything()
    {
        var (path, proposalId) = ProjectWithAProposalThatAddsAWord();
        var proposal = ProjectStoreCommand.Run<Contract.Model.Proposal>(path, Version, (database, _) =>
            CommandOutcome<Contract.Model.Proposal>.Success(ProposalJsonParser.Parse(
                JobCommands.CanonicalProposalJson(new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)))))).Value!;
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "cancelled dry run");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ProposalDryRunner.Run(scratch,
            PrerequisiteExecutionPlan.CreateFromFrozen(proposal, [], []), cancellationToken: cancelled.Token));
    }
}

/// <summary>Pins <c>trace --proposal</c> against the real parser: a Proposal that adds a form changes the reading.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class WordTraceProposalAfterParserTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.WordTraceProposalAfterParserTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [RealParserFact]
    public void AProposalThatAddsAnAlternateFormParsesTheWordOnlyAfterIt()
    {
        Directory.CreateDirectory(_root);
        string path;
        string ws;
        string entryId;
        using (var cache = pristine.NewScratch())
        {
            RealParserProject.PrepareForParsing(cache, "b", "a", "g", "o", "u");
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            SIL.LCModel.ILexEntry? entry = null;
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var category = cache.ServiceLocator.GetInstance<SIL.LCModel.IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                category.Name.set_String(cache.DefaultAnalWs, "Synthetic noun");
                var slot = cache.ServiceLocator.GetInstance<SIL.LCModel.IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(slot);
                slot.Optional = true;
                var template = cache.ServiceLocator.GetInstance<SIL.LCModel.IMoInflAffixTemplateFactory>().Create();
                category.AffixTemplatesOS.Add(template);
                template.Final = true;
                template.PrefixSlotsRS.Add(slot);
                entry = cache.ServiceLocator.GetInstance<SIL.LCModel.ILexEntryFactory>().Create(
                    cache.ServiceLocator.GetInstance<SIL.LCModel.IMoMorphTypeRepository>().GetObject(
                        SIL.LCModel.MoMorphTypeTags.kguidMorphStem),
                    SIL.LCModel.Core.Text.TsStringUtils.MakeString("bago", cache.DefaultVernWs), "bago",
                    SandboxGenericMSA.Create(MsaType.kStem, category));
            });
            entryId = CanonicalId.FromGuid(entry!.Guid).Value;
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "alt-form", "Adds an alternate form"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.Compose(new(path, "0.1.0", "alt-form",
        [
            new ComposeStepRequest("compose-author-alternate-form", JsonSerializer.SerializeToElement(new
            {
                entry = entryId, form = "bagu", formWs = ws,
                morphType = CanonicalId.FromGuid(SIL.LCModel.MoMorphTypeTags.kguidMorphStem).Value,
            }), null, null),
        ]), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, "0.1.0", "alt-form", "A second form of the stem.").Succeeded);
        var finalized = ProposalCommands.Finalize(new(path, "0.1.0", "alt-form"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);

        var before = WordTraceQuery.Query(new WordTraceRequest(path, "bagu"), tracer, CancellationToken.None);
        var after = WordTraceQuery.Query(new WordTraceRequest(path, "bagu", finalized.Value!.ProposalId), tracer, CancellationToken.None);

        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.False(before.Value!.Parsed);
        Assert.True(after.Value!.Parsed);
        Assert.False(after.Value.Before!.Parsed);
        Assert.Empty(after.Value.Before.Analyses);
        Assert.Equal("after Proposal " + finalized.Value.ProposalId, after.Value.Subject!.TracedAgainst);
    }
}
