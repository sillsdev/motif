using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Checks that one intent takes an exception feature off every rule branch and stem that carries it, and nothing else.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class RemoveExceptionFeatureComposerTests(
    PristineProjectFixture pristine,
    RemoveExceptionFeatureComposerTests.SharedFeatureFixture shared)
    : IClassFixture<RemoveExceptionFeatureComposerTests.SharedFeatureFixture>
{
    /// <summary>Builds the shared exception-feature fixture once via direct handlers and snapshots it.</summary>
    public sealed class SharedFeatureFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-remove-exception-feature-");
        private readonly string _templateDir;
        private string? _fwDataName;
        private ProjectState? _state;
        private LcmCache? _readOnlyCache;
        private int _next;

        public SharedFeatureFixture()
        {
            _templateDir = Path.Combine(_root, "template");
        }

        internal (LcmCache Cache, ProjectIds Ids) OpenProjectCopy(PristineProjectFixture pristine)
        {
            var state = EnsureTemplate(pristine);
            var copyDir = Path.Combine(_root, "copy-" + Interlocked.Increment(ref _next));
            if (Directory.Exists(copyDir))
                Directory.Delete(copyDir, recursive: true);
            CopyDirectory(_templateDir, copyDir);
            var cache = new FwDataProjectLoader().LoadScratchCopy(Path.Combine(copyDir, state.FwDataName));
            return (cache, state.Ids);
        }

        internal (LcmCache Cache, ProjectIds Ids) OpenReadOnly(PristineProjectFixture pristine)
        {
            var state = EnsureTemplate(pristine);
            if (_readOnlyCache is null)
            {
                var readDir = Path.Combine(_root, "readonly");
                if (Directory.Exists(readDir))
                    Directory.Delete(readDir, recursive: true);
                CopyDirectory(_templateDir, readDir);
                _readOnlyCache = new FwDataProjectLoader()
                    .LoadScratchCopy(Path.Combine(readDir, state.FwDataName));
            }
            return (_readOnlyCache, state.Ids);
        }

        private ProjectState EnsureTemplate(PristineProjectFixture pristine)
        {
            if (_state is not null) return _state;

            string sourceDir;
            ProjectIds ids;
            using (var cache = pristine.NewScratch())
            {
                RealParserProject.PrepareForParsing(cache, "u", "i", "a", "n");
                var verb = AddCategory(cache, "Verb");
                var dead = NewFeature(cache, "Retains");
                var live = NewFeature(cache, "Other");
                var excluding = NewRule(cache, "excludes dead");
                var requiring = NewRule(cache, "requires dead and live");
                var untouched = NewRule(cache, "only live");
                Execute(cache, EditPhonologicalRuleFeaturesComposer.Build(cache,
                    new(excluding, ExcludedFeatures: [dead])));
                Execute(cache, EditPhonologicalRuleFeaturesComposer.Build(cache,
                    new(requiring, RequiredFeatures: [dead, live])));
                Execute(cache, EditPhonologicalRuleFeaturesComposer.Build(cache,
                    new(untouched, RequiredFeatures: [live])));
                var stems = Enumerable.Range(0, 3)
                    .Select(i => AddStemDirect(cache, $"kaun{new string('n', i)}", verb)).ToArray();
                var clean = AddStemDirect(cache, "tulog", verb);
                Execute(cache, TagStemsByQueryComposer.Build(cache,
                    new(new StemQuery(FinalLetters: "n"), dead, "affix")));
                Execute(cache, TagStemsByQueryComposer.Build(cache,
                    new(new StemQuery(FinalLetters: "g"), live, "affix")));

                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                _fwDataName = Path.GetFileName(cache.ProjectId.Path);
                ids = new ProjectIds(dead, live, excluding, requiring, untouched, stems, clean);
                new FwDataProjectLoader().SavePrivate(cache);
            }

            // Cache is already disposed above so no .fwdata.lock is held when snapshotting.
            CopyDirectoryAtomic(sourceDir, _templateDir);
            _state = new ProjectState(_fwDataName!, ids);
            return _state;
        }

        private static void CopyDirectoryAtomic(string sourceDir, string targetDir)
        {
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_readOnlyCache is { IsDisposed: false })
                _readOnlyCache.Dispose();
            TryDeleteDirectory(_root);
        }

        private sealed record ProjectState(string FwDataName, ProjectIds Ids);
    }

    internal sealed record ProjectIds(CanonicalId Dead, CanonicalId Live, CanonicalId ExcludingRule,
        CanonicalId RequiringRule, CanonicalId UntouchedRule, CanonicalId[] Stems, CanonicalId Clean);

    private static void Execute(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);

    private static CanonicalId Phoneme(LcmCache cache, string text) =>
        CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
            .SelectMany(phoneme => phoneme.CodesOS.Select(code => (Code: code, Phoneme: phoneme)))
            .Single(pair => pair.Code.Representation.get_String(cache.DefaultVernWs)?.Text == text).Phoneme.Guid);

    private static CanonicalId NewRule(LcmCache cache, string name)
    {
        var operations = AuthorPhonologicalRuleComposer.Build(cache, new(name,
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Phoneme(cache, "u"))],
            [new(Phoneme: Phoneme(cache, "i"))], [new(Phoneme: Phoneme(cache, "a"))],
            [new(Phoneme: Phoneme(cache, "n"))],
            cache.LangProject.PhonologicalDataOA.PhonRulesOS is { Count: > 0 } rules
                ? new Placement(CanonicalId.FromGuid(rules[^1].Guid), null) : null));
        Execute(cache, operations);
        return Assert.Single(operations, op => op.Kind == PhPhonDataPhonRulesOperationKinds.Create).EntityId!.Value;
    }

    private static CanonicalId NewFeature(LcmCache cache, string name)
    {
        var operations = AuthorExceptionFeatureComposer.Build(cache, new(name, Anal(cache), null));
        Execute(cache, operations);
        return Assert.Single(operations, op => op.Kind == CmPossibilityListPossibilitiesOperationKinds.Create)
            .EntityId!.Value;
    }

    private static CanonicalId AddStemDirect(LcmCache cache, string form, CanonicalId category)
    {
        var operations = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category)));
        Execute(cache, operations);
        return Assert.Single(operations, op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create)
            .EntityId!.Value;
    }

    private static CanonicalId AddPrefixDirect(LcmCache cache, string form, CanonicalId category)
    {
        var operations = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category)));
        Execute(cache, operations);
        return Assert.Single(operations, op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create)
            .EntityId!.Value;
    }

    private static bool Carries(LcmCache cache, CanonicalId msa, CanonicalId feature) =>
        Get<IMoStemMsa>(cache, msa).ProdRestrictRC.Any(item => item.Guid == feature.ToGuid());

    private static IPhSegRuleRHS Rhs(LcmCache cache, CanonicalId rule) =>
        ((IPhRegularRule)Get<IPhSegmentRule>(cache, rule)).RightHandSidesOS.Single();

    [Fact]
    public void RemovingAFeatureClearsEveryRuleBranchAndStemThatCarriesItAndNothingElse()
    {
        var (cache, ids) = shared.OpenProjectCopy(pristine);
        using var _ = cache;
        Assert.All(ids.Stems, stem => Assert.True(Carries(cache, stem, ids.Dead)));

        var intent = new RemoveExceptionFeatureIntent(ids.Dead, "Retains");
        var operations = RemoveExceptionFeatureComposer.Build(cache, intent);
        Assert.Equal(3, operations.Count(op => op.Kind == MoStemMsaProdRestrictOperationKinds.RemoveRefProdRestrict));
        Assert.Single(operations, op => op.Kind == PhSegRuleRHSExclRuleFeatsOperationKinds.RemoveRefExclRuleFeats);
        Assert.Single(operations, op => op.Kind == PhSegRuleRHSReqRuleFeatsOperationKinds.RemoveRefReqRuleFeats);
        Assert.Equal(UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, operations[^1].Kind);
        Assert.Equal(6, operations.Count);
        var deadWrapper = Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA.PossibilitiesOS
            .OfType<IPhPhonRuleFeat>(), w => w.ItemRA?.Guid == ids.Dead.ToGuid()).Guid;
        Execute(cache, operations);

        Assert.False(Exists(cache, ids.Dead));
        Assert.DoesNotContain(cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA.PossibilitiesOS, w => w.Guid == deadWrapper);
        Assert.Contains(cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA.PossibilitiesOS.OfType<IPhPhonRuleFeat>(),
            w => w.ItemRA?.Guid == ids.Live.ToGuid());

        Assert.All(ids.Stems, stem => Assert.False(Carries(cache, stem, ids.Dead)));
        Assert.True(Carries(cache, ids.Clean, ids.Live));
        Assert.Empty(Rhs(cache, ids.ExcludingRule).ExclRuleFeatsRC);
        Assert.Equal([ids.Live.ToGuid()], Rhs(cache, ids.RequiringRule).ReqRuleFeatsRC.Select(w => w.ItemRA.Guid));
        Assert.Equal([ids.Live.ToGuid()], Rhs(cache, ids.UntouchedRule).ReqRuleFeatsRC.Select(w => w.ItemRA.Guid));
    }

    [Fact]
    public void KeepingTheFeatureRemovesOnlyTheReferencesAndLeavesTheItemAndItsWrapper()
    {
        var (cache, ids) = shared.OpenProjectCopy(pristine);
        using var _c = cache;
        var intent = new RemoveExceptionFeatureIntent(ids.Dead, "Retains", KeepFeature: true);

        var operations = RemoveExceptionFeatureComposer.Build(cache, intent);
        Assert.Equal(5, operations.Count);
        Assert.DoesNotContain(operations, op => op.Kind == UnusedObjectDeleteOperationKinds.DeleteExceptionFeature);
        Execute(cache, operations);

        Assert.True(Exists(cache, ids.Dead));
        Assert.Contains(cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA.PossibilitiesOS.OfType<IPhPhonRuleFeat>(),
            w => w.ItemRA?.Guid == ids.Dead.ToGuid());
        Assert.Empty(RemoveExceptionFeatureComposer.Build(cache, intent));
        Assert.Contains("kept (keepFeature)", Assert.Single(RemoveExceptionFeatureComposer.Summarize(cache, intent)).Name);
    }

    [Fact]
    public void AnAffixThatNamesTheFeatureIsNotEditedKeepsTheFeatureAndTheSummaryWarnsItWillMatchNoStem()
    {
        var (cache, ids) = shared.OpenProjectCopy(pristine);
        using var _c = cache;
        var verb = AddCategory(cache, "Noun");
        var prefix = AddPrefixDirect(cache, "ku", verb);
        Execute(cache, EditExceptionFeaturesComposer.Build(cache, new(prefix, [ids.Dead])));
        var derivational = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("pag",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "pag", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, verb, verb)));
        Execute(cache, derivational);
        var derivationalMsa = Assert.Single(derivational,
            op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create).EntityId!.Value;
        Execute(cache, EditDerivationalAffixRestrictionComposer.Build(cache,
            new(derivationalMsa, FromExceptionFeatures: [ids.Dead], ToExceptionFeatures: [ids.Dead])));
        var intent = new RemoveExceptionFeatureIntent(ids.Dead, "Retains");

        Assert.Equal(2, RemoveExceptionFeatureComposer.Evaluate(cache, intent).OtherReferrers);
        var operations = RemoveExceptionFeatureComposer.Build(cache, intent);
        Assert.Equal(5, operations.Count);
        Assert.DoesNotContain(operations, op => op.Kind == UnusedObjectDeleteOperationKinds.DeleteExceptionFeature);
        var summary = Assert.Single(RemoveExceptionFeatureComposer.Summarize(cache, intent)).Name;
        Assert.Contains("2 affix analyses still name this feature", summary);
        Assert.Contains("will match no stem", summary);
        Assert.Contains("compose-edit-exception-features", summary);
        Assert.Contains("compose-edit-derivational-affix-restriction", summary);
        Execute(cache, operations);

        Assert.Contains(ids.Dead.ToGuid(), Get<IMoInflAffMsa>(cache, prefix).FromProdRestrictRC.Select(item => item.Guid));
        Assert.Contains(ids.Dead.ToGuid(), Get<IMoDerivAffMsa>(cache, derivationalMsa).ToProdRestrictRC.Select(item => item.Guid));
        Assert.All(ids.Stems, stem => Assert.False(Carries(cache, stem, ids.Dead)));
    }

    [Fact]
    public void ARuleBranchThatOnlyRequiresTheFeatureIsWarnedAsWidening()
    {
        var (cache, ids) = shared.OpenProjectCopy(pristine);
        using var _c = cache;
        var only = NewRule(cache, "requires only dead");
        Execute(cache, EditPhonologicalRuleFeaturesComposer.Build(cache, new(only, RequiredFeatures: [ids.Dead])));

        var plan = RemoveExceptionFeatureComposer.Evaluate(cache, new(ids.Dead, "Retains"));

        Assert.Equal(1, plan.Widened);
        Assert.Contains("WARNING: 1 rule branches require only this feature, so afterwards they apply to every stem",
            Assert.Single(RemoveExceptionFeatureComposer.Summarize(cache, new(ids.Dead, "Retains"))).Name);
    }

    [Fact]
    public void DeletingAFeatureHeldByARuleBranchIsRefusedNamingTheBranch()
    {
        var (cache, ids) = shared.OpenReadOnly(pristine);

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            DeleteUnusedObjectsComposer.BuildExceptionFeature(cache, new(ids.Dead, "Retains")));
        Assert.Contains("PhSegRuleRHS", refusal.Message);
    }

    [Fact]
    public void TheSummaryStatesTheCountsFirstAndSaysTheFeatureItemRemains()
    {
        var (cache, ids) = shared.OpenReadOnly(pristine);

        var summary = Assert.Single(RemoveExceptionFeatureComposer.Summarize(cache, new(ids.Dead, "Retains")));

        Assert.Equal(RemoveExceptionFeatureComposer.SummaryKind, summary.Kind);
        Assert.StartsWith("3 stems and 2 rule branches carry this feature (1 excluded, 1 required);", summary.Name);
        Assert.Contains("0 other objects", summary.Name);
        Assert.Contains("deleted too, as FieldWorks does", summary.Name);
    }

    [Fact]
    public void AStaleNameOrANonFeatureIsRefused()
    {
        var (cache, ids) = shared.OpenReadOnly(pristine);

        var stale = Assert.Throws<InvalidOperationException>(() =>
            RemoveExceptionFeatureComposer.Build(cache, new(ids.Dead, "Wrong")));
        Assert.Contains("not 'Wrong'", stale.Message);
        var notFeature = Assert.Throws<InvalidOperationException>(() =>
            RemoveExceptionFeatureComposer.Build(cache, new(Phoneme(cache, "u"), "u")));
        Assert.Contains("exception features", notFeature.Message);
    }

    [Fact]
    public void DeletingAFeatureWhoseOnlyReferrerIsAnUnheldWrapperDeletesTheWrapperToo()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "u", "i", "a", "n");
        var rule = NewRule(cache, "once excluded");
        var feature = NewFeature(cache, "Gone");
        Execute(cache, EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [feature])));
        Execute(cache, EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [])));
        Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA.PossibilitiesOS);

        Execute(cache, DeleteUnusedObjectsComposer.BuildExceptionFeature(cache, new(feature, "Gone")));

        Assert.False(Exists(cache, feature));
        Assert.Empty(cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA.PossibilitiesOS);
    }

    [Fact]
    public void TheClosedIntentNamesTheFeatureAndItsExpectedName()
    {
        var feature = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var parsed = RemoveExceptionFeatureIntentParser.Parse(JsonDocument.Parse(
            $"{{\"feature\":\"{feature}\",\"expectedName\":\"Retains\"}}").RootElement);
        Assert.Equal("Retains", parsed.ExpectedName);
        Assert.False(parsed.KeepFeature);
        Assert.True(RemoveExceptionFeatureIntentParser.Parse(JsonDocument.Parse(
            $"{{\"feature\":\"{feature}\",\"expectedName\":\"x\",\"keepFeature\":true}}").RootElement).KeepFeature);
        Assert.ThrowsAny<Exception>(() => RemoveExceptionFeatureIntentParser.Parse(JsonDocument.Parse(
            $"{{\"feature\":\"{feature}\"}}").RootElement));
        Assert.ThrowsAny<Exception>(() => RemoveExceptionFeatureIntentParser.Parse(JsonDocument.Parse(
            $"{{\"feature\":\"{feature}\",\"expectedName\":\"x\",\"extra\":1}}").RootElement));
    }
}
