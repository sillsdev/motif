using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>Environments hold one string, so the rewrite is phoneme-driven: literals change, notation stays, nothing is guessed.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class RewriteEnvironmentsTests(
    PristineProjectFixture pristine,
    RewriteEnvironmentsTests.SharedRewriteEnvironmentsCache shared)
    : IDisposable, IClassFixture<RewriteEnvironmentsTests.SharedRewriteEnvironmentsCache>
{
    private const string Script = "க"; // old code for k, in the first vernacular writing system
    private readonly List<LcmCache> _caches = [];

    /// <summary>One initialized project cache with ta-Latn added once and reset between tests.</summary>
    public sealed class SharedRewriteEnvironmentsCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly string _from;
        private readonly int _fromWs;
        private readonly int _toWs;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialResources;

        public SharedRewriteEnvironmentsCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                _from = _cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
                var add = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                    AddVernacularWritingSystemComposer.Build(_cache, new("ta-Latn", null)));
                ProposalApplier.Apply(_cache, add, ScratchDryRun.Of(_cache, add).Anchor, "motif-tests", "", ApplyModes.Person);
                _fromWs = _cache.WritingSystemFactory.GetWsFromStr(_from);
                _toWs = _cache.WritingSystemFactory.GetWsFromStr("ta-Latn");

                var data = _cache.LangProject.PhonologicalDataOA;
                if (data.PhonemeSetsOS.Count == 0)
                {
                    NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
                        data.PhonemeSetsOS.Add(_cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create()));
                }

                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (LcmCache Cache, string From, int FromWs, int ToWs) AcquireClean()
        {
            Reset();
            return (_cache, _from, _fromWs, _toWs);
        }

        private void Reset()
        {
            var data = _cache.LangProject.PhonologicalDataOA;
            var environments = data.EnvironmentsOS
                .Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS
                .Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var markers = data.PhonemeSetsOS
                .SelectMany(set => set.BoundaryMarkersOC
                    .Where(marker => _initialPhonemeSets.Contains(set.Guid)
                        ? !_initialBoundaryMarkers.Contains(marker.Guid)
                        : marker.Guid != LangProjectTags.kguidPhRuleWordBdry &&
                          marker.Guid != LangProjectTags.kguidPhRuleMorphBdry))
                .ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();
            var currentDefault = _cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
            var resetDefault = currentDefault != _from;

            if (environments.Length == 0 && naturalClasses.Length == 0 &&
                phonemes.Length == 0 && markers.Length == 0 &&
                resources.Length == 0 && !resetDefault)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in environments)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in naturalClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in markers)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in resources)
                    if (item.IsValidObject) item.Delete();
                if (resetDefault)
                {
                    var original = _cache.ServiceLocator.WritingSystems.VernacularWritingSystems
                        .Single(system => system.Id == _from);
                    _cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Remove(original);
                    _cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Insert(0, original);
                }
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var cache in _caches.Where(cache => !cache.IsDisposed)) cache.Dispose();
    }

    [Fact]
    public void ScriptLiteralsBecomePhonemicCodesAndClassesAndBoundariesStay()
    {
        var (cache, from, k, _, environment) = Project("/ அ [V] _ # ");
        var plan = RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn"));
        var item = Assert.Single(plan.Environments);
        Assert.True(item.Outcome == "rewritten", item.Reason);
        Assert.Equal("/ a [V] _ #", item.New);
        Apply(cache, plan);
        Assert.Equal("/ a [V] _ #", environment.StringRepresentation.Text);
        Assert.NotNull(k);
    }

    [Fact]
    public void RewritingTwiceChangesNothingTheSecondTime()
    {
        var (cache, from, _, _, environment) = Project("/ # _ க [V]");
        Apply(cache, RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn")));
        Assert.Equal("/ # _ k [V]", environment.StringRepresentation.Text);
        var again = RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn"));
        Assert.Empty(again.Operations);
        Assert.Equal(0, again.Unconverted);
    }

    [Fact]
    public void AnUnsegmentableLiteralIsRefusedNamingTheEnvironmentAndSubstring()
    {
        var (cache, from, _, _, environment) = Project("/ க q _ #");
        var refusal = Assert.ThrowsAny<InvalidOperationException>(() => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn")));
        Assert.Contains(RewriteEnvironmentsComposer.Refused, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("'q'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(CanonicalId.FromGuid(environment.Guid).Value, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing is staged", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMatchedPhonemeWithNoCodeInTheTargetIsRefusedAndNoCodeIsInvented()
    {
        var (cache, from, _, pulli, environment) = Project("/ ் _ #");
        var refusal = Assert.ThrowsAny<InvalidOperationException>(() => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn")));
        Assert.Contains("no code in 'ta-Latn'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("்", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(CanonicalId.FromGuid(environment.Guid).Value, refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(pulli.CodesOS, code => !string.IsNullOrEmpty(code.Representation.get_String(cache.DefaultVernWs).Text));
    }

    [Fact]
    public void AnEmptyCodeBesideAFilledOneDoesNotStopTheRewrite()
    {
        var (cache, from, k, _, _) = Project("/ \u0B95 _ #");
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            k.CodesOS.Add(cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create()));
        Assert.Equal(2, k.CodesOS.Count);
        var plan = RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn"));
        var item = Assert.Single(plan.Environments);
        Assert.True(item.Outcome == "rewritten", item.Reason);
        Assert.Equal("/ k _ #", item.New);
    }

    [Fact]
    public void OptionalParenthesesAreRefusedNotGuessed()
    {
        var (cache, from, _, _, _) = Project("/ ( க ) _ #");
        var refusal = Assert.ThrowsAny<InvalidOperationException>(() => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn")));
        Assert.Contains("optional parentheses", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATargetThatIsNotTheDefaultIsRefusedWithTheRemedy()
    {
        var (cache, from, _, _, _) = Project("/ க _ #", makeDefault: false);
        var refusal = Assert.Throws<InvalidOperationException>(() => RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn")));
        Assert.Contains(RewriteEnvironmentsComposer.NotDefault, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OneDraftThatFillsCodesSetsTheDefaultAndRewritesEnvironmentsAppliesInOrder()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var from = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var add = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", null)));
        ProposalApplier.Apply(cache, add, ScratchDryRun.Of(cache, add).Anchor, "motif-tests", "", ApplyModes.Person);
        var fromWs = cache.WritingSystemFactory.GetWsFromStr(from);
        var services = cache.ServiceLocator;
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            if (data.PhonemeSetsOS.Count == 0) data.PhonemeSetsOS.Add(services.GetInstance<IPhPhonemeSetFactory>().Create());
            foreach (var old in new[] { "k", "a" })
            {
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                data.PhonemeSetsOS[0].PhonemesOC.Add(phoneme);
                var code = phoneme.CodesOS.FirstOrDefault() ?? services.GetInstance<IPhCodeFactory>().Create();
                if (code.Owner is null) phoneme.CodesOS.Add(code);
                code.Representation.set_String(fromWs, TsStringUtils.MakeString(old, fromWs));
            }
            environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString("/ k a _ #", fromWs);
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new(path, version, "route", "Switch to Latin"), TestActors.Person).Succeeded);

        foreach (var (verb, intent) in new[]
        {
            ("compose-transduce-forms", $$"""{"from":"{{from}}","to":"ta-Latn","converter":"Any-Upper"}"""),
            ("compose-set-default-vernacular", """{"ws":"ta-Latn"}"""),
            ("compose-rewrite-environments", $$"""{"from":"{{from}}","to":"ta-Latn"}"""),
        })
        {
            var composed = ProposalCommands.ComposeIntent(new(path, version, "route", verb, intent), TestActors.Person);
            Assert.True(composed.Succeeded, $"{verb}: {composed.Refusal?.Message}");
        }
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, version, "route"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        Proposal stored;
        using (var database = ProjectMotifDatabase.Open(path))
            stored = new ProposalRepository(database).GetFinalized(CanonicalId.Parse(finalized.Value!.ProposalId)).Item2;
        ProposalApplier.Apply(cache, stored, ScratchDryRun.Of(cache, stored).Anchor, "motif-tests", "", ApplyModes.Person);

        Assert.Equal("ta-Latn", cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id);
        Assert.Equal("/ K A _ #", environment.StringRepresentation.Text);
    }

    [Fact]
    public void DropDeletesThePulliFromBothShapes()
    {
        var (cache, from, _, _, environment) = Project("/ \u0B95 \u0BB3 \u0BCD _");
        var other = AddEnvironment(cache, from, "/ [Cw] \u0BCD _ #");
        var plan = RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn", ["\u0BCD"]));
        Assert.All(plan.Environments, item => Assert.True(item.Outcome == "rewritten", item.Reason));
        Assert.Equal(Nfd("/ k ḷ _"), Nfd(plan.Environments[0].New!));
        Assert.Equal("/ [Cw] _ #", plan.Environments[1].New);
        Assert.All(plan.Environments, item => Assert.Equal(1, item.Dropped));
        Apply(cache, plan);
        Assert.Equal(Nfd("/ k ḷ _"), environment.StringRepresentation.Text);
        Assert.Equal("/ [Cw] _ #", other.StringRepresentation.Text);
        var counts = RewriteEnvironmentsComposer.DropCounts(cache, new(from, "ta-Latn", ["\u0BCD"]));
        Assert.Empty(counts);
    }

    [Fact]
    public void AnEnvironmentWhoseCodeIsTheSameInAnotherScriptIsRefusedNotSkipped()
    {
        var (cache, from, _, _, _) = Project("/ \u0BCD _", pulliNew: "\u0BCD");
        AddEnvironment(cache, from, "/ \u0B95 _ #");
        var plan = RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn"));
        Assert.Equal(["refused", "rewritten"], plan.Environments.Select(item => item.Outcome));
        var refusal = Assert.IsType<EnvironmentRewriteRefusal>(Assert.ThrowsAny<InvalidOperationException>(
            () => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn"))));
        Assert.Equal("1", refusal.Facts["environmentCount"]);
        Assert.Contains("not written in the script", plan.Environments[0].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DropRemovesACodeThatTheNewWritingSystemSpellsTheSame()
    {
        var (cache, from, _, _, environment) = Project("/ \u0B95 \u0BCD _", pulliNew: "\u0BCD");
        var plan = RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn", ["\u0BCD"]));
        var item = Assert.Single(plan.Environments);
        Assert.True(item.Outcome == "rewritten", item.Reason);
        Assert.Equal("/ k _", item.New);
        Assert.Equal(1, item.Dropped);
        Apply(cache, plan);
        Assert.Equal("/ k _", environment.StringRepresentation.Text);
    }

    [Fact]
    public void DropCountsAreReportedPerEnvironmentBeforeApply()
    {
        var (cache, from, _, _, _) = Project("/ \u0B95 \u0BCD \u0BCD _");
        var counts = RewriteEnvironmentsComposer.DropCounts(cache, new(from, "ta-Latn", ["\u0BCD"]));
        var item = Assert.Single(counts);
        Assert.Equal("dropped 2 code(s)", item.Name);
    }

    [Fact]
    public void DropThatEmptiesAContextIsRefused()
    {
        var (cache, from, _, _, _) = Project("/ \u0BCD _ #");
        var refusal = Assert.ThrowsAny<InvalidOperationException>(() => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn", ["\u0BCD"])));
        Assert.Contains(RewriteEnvironmentsComposer.EmptyContext, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADropCodeThatIsNoPhonemesCodeIsRefused()
    {
        var (cache, from, _, _, _) = Project("/ \u0B95 _ #");
        var refusal = Assert.Throws<InvalidOperationException>(() => RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn", ["q"])));
        Assert.Contains(RewriteEnvironmentsComposer.UnknownDrop, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("'q'", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusalOfManyEnvironmentsListsEveryOneInDetail()
    {
        var (cache, from, _, _, _) = Project("/ q _ #");
        for (var number = 1; number < 25; number++) AddEnvironment(cache, from, $"/ q{number} _ #");
        var refusal = Assert.IsType<EnvironmentRewriteRefusal>(Assert.ThrowsAny<InvalidOperationException>(
            () => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn"))));
        Assert.Equal("25", refusal.Facts["environmentCount"]);
        var envelope = new SIL.Motif.Contract.Responses.FailureEnvelope(refusal.Reason, refusal.Message, refusal.Facts, refusal.Code);
        using var document = System.Text.Json.JsonDocument.Parse(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(envelope));
        var listed = document.RootElement.GetProperty("detail").GetProperty("environments");
        Assert.Equal(25, listed.GetArrayLength());
        Assert.All(listed.EnumerateArray(), item =>
        {
            Assert.False(string.IsNullOrEmpty(item.GetProperty("id").GetString()));
            Assert.StartsWith("/ q", item.GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(item.GetProperty("reason").GetString()));
        });
        Assert.True(refusal.Message.Length < 1500);
    }

    [Fact]
    public void DropMatchesOnlyCodesOfTheOldWritingSystem()
    {
        // "a" is a ta-Latn code, so it is no code of the old script.
        var (cache, from, _, _, _) = Project("/ \u0B85 _ #");
        var refusal = Assert.Throws<InvalidOperationException>(() => RewriteEnvironmentsComposer.Plan(cache, new(from, "ta-Latn", ["a"])));
        Assert.Contains(RewriteEnvironmentsComposer.UnknownDrop, refusal.Message, StringComparison.Ordinal);
        // A ta-Latn code spelled "a" stays; only the old-script அ is dropped.
        var (cache2, from2, _, _, _) = Project("/ \u0B95 a \u0B85 _ #");
        var plan = RewriteEnvironmentsComposer.Plan(cache2, new(from2, "ta-Latn", ["\u0B85"]));
        var item = Assert.Single(plan.Environments);
        Assert.True(item.Outcome == "rewritten", item.Reason);
        Assert.Equal("/ k a _ #", item.New);
        Assert.Equal(1, item.Dropped);
    }

    [Fact]
    public void ADetailKeyHoldingPlainTextIsWrittenAsAString()
    {
        var facts = new Dictionary<string, string> { ["environments"] = "not json", ["other"] = "x" };
        var envelope = new SIL.Motif.Contract.Responses.FailureEnvelope(SIL.Motif.Contract.Responses.FailureReason.Refused, "m", facts, "c");
        using var document = System.Text.Json.JsonDocument.Parse(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(envelope));
        Assert.Equal("not json", document.RootElement.GetProperty("detail").GetProperty("environments").GetString());
    }

    [Fact]
    public void ARefusalOfOverAThousandEnvironmentsListsEveryOneInDetail()
    {
        const int count = 1050;
        var (cache, from, _, _, _) = Project("/ q _ #");
        for (var number = 1; number < count; number++) AddEnvironment(cache, from, $"/ q{number} _ #");
        var refusal = Assert.IsType<EnvironmentRewriteRefusal>(Assert.ThrowsAny<InvalidOperationException>(
            () => RewriteEnvironmentsComposer.Build(cache, new(from, "ta-Latn"))));
        Assert.Equal(count.ToString(), refusal.Facts["environmentCount"]);
        Assert.False(refusal.Facts.ContainsKey("environmentsTruncated"));
        var bounded = SIL.Motif.Contract.Commands.RefusalText.Bound(refusal.Facts);
        var envelope = new SIL.Motif.Contract.Responses.FailureEnvelope(refusal.Reason, refusal.Message, bounded, refusal.Code);
        using var document = System.Text.Json.JsonDocument.Parse(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(envelope));
        var listed = document.RootElement.GetProperty("detail").GetProperty("environments");
        Assert.Equal(count, listed.GetArrayLength());
        Assert.All(listed.EnumerateArray(), item =>
        {
            Assert.False(string.IsNullOrEmpty(item.GetProperty("id").GetString()));
            Assert.StartsWith("/ q", item.GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(item.GetProperty("reason").GetString()));
        });
        Assert.Equal($"/ q{count - 1} _ #", listed[count - 1].GetProperty("text").GetString());
    }

    // LibLCM stores strings decomposed, so the stored environment is NFD whatever form a literal is typed in.
    private static string Nfd(string text) => text.Normalize(System.Text.NormalizationForm.FormD);

    private static IPhEnvironment AddEnvironment(LcmCache cache, string from, string text)
    {
        var fromWs = cache.WritingSystemFactory.GetWsFromStr(from);
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(text, fromWs);
        });
        return environment;
    }

    private static void Apply(LcmCache cache, RewriteEnvironmentsPlan plan)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests", "", ApplyModes.Person);
    }

    // Seeds phonemes a, k and pulli (pulli has no new code), class V and one environment.
    private (LcmCache Cache, string From, IPhPhoneme K, IPhPhoneme Pulli, IPhEnvironment Environment) Project(string text, bool makeDefault = true, string? pulliNew = null)
    {
        var (cache, from, fromWs, toWs) = shared.AcquireClean();
        var services = cache.ServiceLocator;
        IPhPhoneme Make(IPhPhonemeSet set, string old, string? @new)
        {
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            var code = phoneme.CodesOS.FirstOrDefault() ?? services.GetInstance<IPhCodeFactory>().Create();
            if (code.Owner is null) phoneme.CodesOS.Add(code);
            code.Representation.set_String(fromWs, TsStringUtils.MakeString(old, fromWs));
            if (@new is not null) code.Representation.set_String(toWs, TsStringUtils.MakeString(@new, toWs));
            return phoneme;
        }
        IPhPhoneme k = null!, pulli = null!;
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS[0];
            var a = Make(set, "அ", "a");
            k = Make(set, Script, "k");
            pulli = Make(set, "்", pulliNew);
            var l = Make(set, "ள", "ḷ");
            var vowels = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(vowels);
            vowels.Abbreviation.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("V", cache.DefaultAnalWs));
            vowels.SegmentsRC.Add(a);
            var cw = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(cw);
            cw.Abbreviation.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Cw", cache.DefaultAnalWs));
            cw.SegmentsRC.Add(k);
            cw.SegmentsRC.Add(l);
            environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(text, fromWs);
            if (makeDefault)
            {
                var vernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.ToList();
                var target = vernacular.Single(system => system.Id == "ta-Latn");
                cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Remove(target);
                cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Insert(0, target);
            }
        });
        return (cache, from, k, pulli, environment);
    }
}
