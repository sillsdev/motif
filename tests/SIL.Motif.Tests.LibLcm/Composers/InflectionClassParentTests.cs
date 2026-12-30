using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;
using static SIL.Motif.Tests.Composers.RealParserReadings;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// "All classes except X" in FieldWorks terms: X stays top-level, the other classes become subclasses of one parent, an
/// affix is restricted to the parent, and a default class under the parent keeps unclassed stems.
/// </summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class InflectionClassParentTests(InflectionClassParentTests.SharedCache shared)
    : IClassFixture<InflectionClassParentTests.SharedCache>
{
    /// <summary>One initialized project cache reset in memory before each test to avoid per-test copies.</summary>
    public sealed class SharedCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly IPartOfSpeech _noun;
        private readonly ITsString _initialNounName;
        private readonly IMoInflClass? _initialNounDefaultClass;
        private readonly HashSet<Guid> _initialSubPos;
        private readonly HashSet<Guid> _initialInflClasses;
        private readonly HashSet<Guid> _initialEntries;
        private readonly bool _initialPhonRuleFeatsWasNull;
        private readonly HashSet<Guid> _initialPhonRuleFeats;
        private readonly HashSet<Guid> _initialCompoundRules;
        private bool _dirty;

        internal CanonicalId NounId { get; }

        public SharedCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                NounId = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
                _noun = Get<IPartOfSpeech>(_cache, NounId);
                _initialNounName = _noun.Name.get_String(_cache.DefaultAnalWs);
                _initialNounDefaultClass = _noun.DefaultInflectionClassRA;
                _initialSubPos = _noun.SubPossibilitiesOS.Select(p => p.Guid).ToHashSet();
                _initialInflClasses = _noun.InflectionClassesOC.Select(c => c.Guid).ToHashSet();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(e => e.Guid).ToHashSet();
                var phonRuleFeats = _cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA;
                _initialPhonRuleFeatsWasNull = phonRuleFeats is null;
                _initialPhonRuleFeats = phonRuleFeats?.PossibilitiesOS.Select(f => f.Guid).ToHashSet() ?? [];
                _initialCompoundRules = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS
                    .Select(r => r.Guid).ToHashSet();
            }
            catch
            {
                if (!_cache.IsDisposed) _cache.Dispose();
                throw;
            }
        }

        internal LcmCache AcquireClean()
        {
            if (_dirty) Reset();
            _dirty = true;
            return _cache;
        }

        private void Reset()
        {
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(e => !_initialEntries.Contains(e.Guid)).ToArray();
            var phonology = _cache.LangProject.PhonologicalDataOA;
            var phonRuleFeats = phonology.PhonRuleFeatsOA;
            var extraPhonRuleFeats = phonRuleFeats is null || _initialPhonRuleFeatsWasNull
                ? []
                : phonRuleFeats.PossibilitiesOS.Where(f => !_initialPhonRuleFeats.Contains(f.Guid)).ToArray();
            var dropPhonRuleFeats = _initialPhonRuleFeatsWasNull && phonRuleFeats is not null;
            var compoundRules = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS
                .Where(r => !_initialCompoundRules.Contains(r.Guid)).ToArray();
            var subPos = _noun.SubPossibilitiesOS
                .Where(p => !_initialSubPos.Contains(p.Guid)).ToArray();
            var inflClasses = _noun.InflectionClassesOC
                .Where(c => !_initialInflClasses.Contains(c.Guid)).ToArray();

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                _noun.DefaultInflectionClassRA = _initialNounDefaultClass;
                _noun.Name.set_String(_cache.DefaultAnalWs, _initialNounName);
                foreach (var entry in entries) entry.Delete();
                if (dropPhonRuleFeats) phonology.PhonRuleFeatsOA = null;
                else foreach (var feat in extraPhonRuleFeats) feat.Delete();
                foreach (var rule in compoundRules) rule.Delete();
                foreach (var pos in subPos) pos.Delete();
                foreach (var cls in inflClasses) cls.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    // Execute setup operations directly; DryRunOf below still exercises ProposalDryRunner on a file copy.
    private static Proposal ApplyDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return Proposal(operations);
    }

    private static CanonicalId AddClass(LcmCache cache, CanonicalId category, string name) =>
        Created(ApplyDirect(cache, AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddPrefix(
        LcmCache cache, string form, CanonicalId category)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddLocalStem(
        LcmCache cache, string form, CanonicalId category, CanonicalId? inflectionClass = null)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category, InflectionClass: inflectionClass))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    // Dry-run on a file copy without repeating TrialCandidateParity's extra apply cache for warning checks.
    private static SIL.Motif.Model.DryRun.DryRun DryRunOf(LcmCache cache, Proposal proposal)
    {
        var fwDataPath = cache.ProjectId.Path;
        if (string.IsNullOrWhiteSpace(fwDataPath) || !File.Exists(fwDataPath))
        {
            throw new InvalidOperationException(
                $"Cannot build a scratch from this cache: its ProjectId.Path is '{fwDataPath}', which is " +
                "not a file on disk. Only file-backed projects can be copied (ADR 0017).");
        }

        new FwDataProjectLoader().SavePrivate(cache);
        var scratchRoot = MachineScope.Scratch("SIL.Motif.Tests.Scratch", Guid.NewGuid().ToString("N"));
        LcmCache scratchCache;
        try
        {
            scratchCache = new ScratchCacheFactory().CreateFromFileCopy(fwDataPath, scratchRoot);
        }
        catch
        {
            try { if (Directory.Exists(scratchRoot)) Directory.Delete(scratchRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }

        using var scratch = DryRunScratch.Adopt(
            scratchCache,
            $"test file copy of {fwDataPath}",
            onDisposed: () =>
            {
                try { Directory.Delete(scratchRoot, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            });

        var appliedProposalIds = ProjectAppliedLog.ReadAll(cache)
            .Select(entry => entry.ProposalId)
            .ToArray();
        var plan = PrerequisiteExecutionPlan.Create(proposal, Array.Empty<Proposal>(), appliedProposalIds);
        return ProposalDryRunner.Run(scratch, plan);
    }

    [Fact]
    public void MovingClassesUnderAParentLowersToSubclassesAndKeepsStemsAndSubclasses()
    {
        var cache = shared.AcquireClean();
        var category = shared.NounId;
        var x = AddClass(cache, category, "X");
        var a = AddClass(cache, category, "A");
        var b = AddClass(cache, category, "B");
        var parent = AddClass(cache, category, "P");
        var stem = AddLocalStem(cache, "mama", category, a);

        var operations = EditInflectionClassParentComposer.Build(cache, new(a, parent));
        Assert.Equal(MoInflClassMoveOperationKinds.MoveToOwner, Assert.Single(operations).Kind);
        ApplyDirect(cache, operations);
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(b, parent)));

        var p = Get<IMoInflClass>(cache, parent);
        Assert.Equivalent(new[] { a.ToGuid(), b.ToGuid() }, p.SubclassesOC.Select(c => c.Guid).ToArray());
        Assert.Equal(category.ToGuid(), Get<IMoInflClass>(cache, x).Owner.Guid);
        Assert.Equal(p.Guid, Get<IMoInflClass>(cache, a).Owner.Guid);
        Assert.Equal(a.ToGuid(), Get<IMoStemMsa>(cache, stem.Msa).InflectionClassRA.Guid);

        // A parent moves with its subclasses, never under itself or its own subclass, and back to the top level.
        Assert.Throws<InvalidOperationException>(() => EditInflectionClassParentComposer.Build(cache, new(parent, a)));
        Assert.Throws<InvalidOperationException>(() => EditInflectionClassParentComposer.Build(cache, new(parent, parent)));
        Assert.Throws<InvalidOperationException>(() => EditInflectionClassParentComposer.Build(cache, new(a, parent)));
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(parent, x)));
        Assert.Equal(2, Get<IMoInflClass>(cache, parent).SubclassesOC.Count);
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(a, null)));
        Assert.Equal(category.ToGuid(), Get<IMoInflClass>(cache, a).Owner.Guid);
    }

    [Fact]
    public void ExcludeIsRefusedNamingTheRecipeAndThePage()
    {
        var affix = Json(new { target = "x", expectedInflectionClasses = Array.Empty<string>(), exclude = new[] { "y" } });
        var failure = Assert.Throws<ContractParseException>(() => EditAffixInflectionClassesIntentParser.Parse(affix));
        Assert.Contains("compose-edit-inflection-class-parent", failure.Message, StringComparison.Ordinal);
        Assert.Contains("default class", failure.Message, StringComparison.Ordinal);
        Assert.Contains("docs/parser-help/workflow/inflection-classes-all-except.md", failure.Message, StringComparison.Ordinal);
        var parent = Json(new { @class = "x", parent = (string?)null, excludeClasses = true });
        Assert.Contains("compose-edit-affix-inflection-classes",
            Assert.Throws<ContractParseException>(() => EditInflectionClassParentIntentParser.Parse(parent)).Message,
            StringComparison.Ordinal);
    }

    private static IEnumerable<string> Warnings(SIL.Motif.Model.DryRun.DryRun dryRun) => dryRun.ExpectedEffects
        .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]);

    [Fact]
    public void RestrictingAnAffixWarnsAboutUnclassedStemsUnlessADefaultIsSetOrInherited()
    {
        var cache = shared.AcquireClean();
        var noun = shared.NounId;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IPartOfSpeech>(cache, noun).Name.set_String(cache.DefaultAnalWs, "Noun"));
        var cls = AddClass(cache, noun, "P");
        var existing = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Where(stem => stem.InflectionClassRA is null && stem.Owner is ILexEntry && stem.PartOfSpeechRA is { } pos &&
                LexicalFormAuthoring.InCategoryOrAncestor(Get<IPartOfSpeech>(cache, noun), pos))
            .Select(stem => stem.Owner.Guid).Distinct().Count();
        AddLocalStem(cache, "mama", noun, cls);
        AddLocalStem(cache, "tata", noun);
        AddLocalStem(cache, "kiki", noun);
        var (_, _, form) = AddPrefix(cache, "ni", noun);
        var restrict = EditAffixInflectionClassesComposer.Build(cache, new(form, [], [cls]));

        var warning = Assert.Single(Warnings(DryRunOf(cache, Proposal(restrict))));
        Assert.StartsWith($"{existing + 2} unclassed stems of Noun cannot take ni", warning, StringComparison.Ordinal);
        Assert.Contains("default inflection class", warning, StringComparison.Ordinal);

        // With a default on the category the same Draft is clean.
        ApplyDirect(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, null, cls)));
        Assert.Empty(Warnings(DryRunOf(cache, Proposal(restrict))));

        // Clearing it brings the warning back.
        ApplyDirect(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, cls, null)));
        Assert.Single(Warnings(DryRunOf(cache, Proposal(restrict))));
    }

    private static string[] ReachWarnings(SIL.Motif.Model.DryRun.DryRun dryRun) =>
        Warnings(dryRun).Where(text => text.Contains("changes class reach", StringComparison.Ordinal)).ToArray();

    [Fact]
    public void ReparentingNamesTheAllomorphAndTheDerivationalFromClassWhoseReachChanges()
    {
        var cache = shared.AcquireClean();
        var noun = shared.NounId;
        var parent = AddClass(cache, noun, "P");
        var moved = AddClass(cache, noun, "C");
        var unrelated = AddClass(cache, noun, "Z");
        var (_, _, ni) = AddPrefix(cache, "ni", noun);
        var (_, _, ku) = AddPrefix(cache, "ku", noun);
        ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [parent])));
        ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(ku, [], [unrelated])));
        var (derivation, _, _) = AddPrefix(cache, "mu", noun);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = Get<ILexEntry>(cache, derivation);
            var msa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.FromInflectionClassRA = Get<IMoInflClass>(cache, parent);
        });

        var warnings = ReachWarnings(DryRunOf(cache,
            Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, parent)))));

        var allomorphs = Assert.Single(warnings, text => text.Contains("allomorph restriction(s)", StringComparison.Ordinal));
        Assert.Contains("gain C and its 0 subclasses", allomorphs, StringComparison.Ordinal);
        Assert.Contains("allomorph ni", allomorphs, StringComparison.Ordinal);
        Assert.Contains("(restricted to P)", allomorphs, StringComparison.Ordinal);
        Assert.DoesNotContain("allomorph ku", allomorphs, StringComparison.Ordinal);
        var from = Assert.Single(warnings, text => text.Contains("derivational from-class restriction(s)", StringComparison.Ordinal));
        Assert.Contains("derivational affix", from, StringComparison.Ordinal);
        Assert.Contains("(from class P)", from, StringComparison.Ordinal);
        Assert.DoesNotContain("restricted to Z", string.Join("\n", warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void ReparentingToTheTopLevelNamesWhatTheMovedSubtreeLeavesAndAnUnrelatedClassIsSilent()
    {
        var cache = shared.AcquireClean();
        var noun = shared.NounId;
        var parent = AddClass(cache, noun, "P");
        var moved = AddClass(cache, noun, "C");
        var unrelated = AddClass(cache, noun, "Z");
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(moved, parent)));
        var (_, _, ni) = AddPrefix(cache, "ni", noun);
        ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [unrelated])));
        var stem = AddLocalStem(cache, "mama", noun, moved);

        // Only an affix restricted to Z exists, and Z is on neither owner chain: nothing to name.
        Assert.Empty(ReachWarnings(DryRunOf(cache, Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, null))))));

        var (_, _, ku) = AddPrefix(cache, "ku", noun);
        ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(ku, [], [parent])));
        var warnings = ReachWarnings(DryRunOf(cache, Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, null)))));
        Assert.Contains(warnings, text => text.Contains("allomorph restriction(s) lose C", StringComparison.Ordinal) &&
            text.Contains("allomorph ku", StringComparison.Ordinal) && text.Contains("(restricted to P)", StringComparison.Ordinal));
        Assert.Contains(warnings, text => text.Contains("stem class(es) are no longer reached by affixes restricted to P", StringComparison.Ordinal) &&
            text.Contains($"stem mama (class C) [{stem.Msa.Value}]", StringComparison.Ordinal));
    }

    [Fact]
    public void ReparentingNamesAPhonologicalRuleFeatureAndACompoundRuleOutputClass()
    {
        var cache = shared.AcquireClean();
        var noun = shared.NounId;
        var parent = AddClass(cache, noun, "P");
        var moved = AddClass(cache, noun, "C");
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var phonology = cache.LangProject.PhonologicalDataOA;
            phonology.PhonRuleFeatsOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var feat = cache.ServiceLocator.GetInstance<IPhPhonRuleFeatFactory>().Create();
            phonology.PhonRuleFeatsOA.PossibilitiesOS.Add(feat);
            feat.Name.set_String(cache.DefaultAnalWs, "classP");
            feat.ItemRA = Get<IMoInflClass>(cache, parent);
            var rule = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "N-N");
            var output = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            rule.OverridingMsaOA = output;
            output.InflectionClassRA = Get<IMoInflClass>(cache, moved);
        });

        var warnings = ReachWarnings(DryRunOf(cache,
            Proposal(EditInflectionClassParentComposer.Build(cache, new(moved, parent)))));

        Assert.Contains(warnings, text => text.Contains("phonological rule feature(s) gain C", StringComparison.Ordinal) &&
            text.Contains("phonological rule feature classP (names class P)", StringComparison.Ordinal));
        Assert.Contains(warnings, text => text.Contains("compound rule N-N output (class C)", StringComparison.Ordinal));
    }

    [Fact]
    public void AClassMovedOutOfAClassThatAlsoLeavesIsJudgedAgainstTheOriginalChain()
    {
        var cache = shared.AcquireClean();
        var noun = shared.NounId;
        var x = AddClass(cache, noun, "X");
        var b = AddClass(cache, noun, "B");
        var a = AddClass(cache, noun, "A");
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(b, x)));
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(a, b)));
        AddLocalStem(cache, "mama", noun, a);
        var (_, _, ni) = AddPrefix(cache, "ni", noun);
        ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(ni, [], [x])));

        var operations = EditInflectionClassParentComposer.Build(cache, new(b, null))
            .Concat(EditInflectionClassParentComposer.Build(cache, new(a, null))).ToArray();
        var warnings = ReachWarnings(DryRunOf(cache, Proposal(operations)));

        Assert.Contains(warnings, text => text.Contains("stem class(es) are no longer reached by affixes restricted to", StringComparison.Ordinal) &&
            text.Contains("stem mama (class A)", StringComparison.Ordinal));
    }

    [Fact]
    public void ADefaultOutsideTheRestrictedClassesStillWarnsAndNamesIt()
    {
        var cache = shared.AcquireClean();
        var noun = shared.NounId;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<IPartOfSpeech>(cache, noun).Name.set_String(cache.DefaultAnalWs, "Noun"));
        var parent = AddClass(cache, noun, "P");
        var x = AddClass(cache, noun, "X");
        var child = AddClass(cache, noun, "A");
        ApplyDirect(cache, EditInflectionClassParentComposer.Build(cache, new(child, parent)));
        AddLocalStem(cache, "tata", noun);
        var (_, _, form) = AddPrefix(cache, "ni", noun);
        var restrict = EditAffixInflectionClassesComposer.Build(cache, new(form, [], [parent]));

        // A default under P (here a subclass) is within the restriction: no warning.
        ApplyDirect(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, null, child)));
        Assert.Empty(Warnings(DryRunOf(cache, Proposal(restrict))));

        // A default that is the top-level X is outside P: the Tamil trap.
        ApplyDirect(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(noun, child, x)));
        var warning = Assert.Single(Warnings(DryRunOf(cache, Proposal(restrict))));
        Assert.Contains("default class X of Noun is outside P", warning, StringComparison.Ordinal);
        Assert.Contains("unclassed stems cannot take ni", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInheritedParentCategoryDefaultClearsTheWarning()
    {
        var cache = shared.AcquireClean();
        var parentPos = shared.NounId;
        IPartOfSpeech child = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            child = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            Get<IPartOfSpeech>(cache, parentPos).SubPossibilitiesOS.Add(child);
            child.Name.set_String(cache.DefaultAnalWs, "child");
        });
        var childId = Id(child);
        var cls = AddClass(cache, parentPos, "P");
        AddLocalStem(cache, "tata", childId);
        var (_, _, form) = AddPrefix(cache, "ni", childId);
        var restrict = EditAffixInflectionClassesComposer.Build(cache, new(form, [], [cls]));
        Assert.Single(Warnings(DryRunOf(cache, Proposal(restrict))));

        ApplyDirect(cache, EditPartOfSpeechInflectionClassDefaultComposer.Build(cache, new(parentPos, null, cls)));
        Assert.Empty(Warnings(DryRunOf(cache, Proposal(restrict))));
    }

    [Fact]
    public void DuplicateCategoryTouchesPreserveExactCountsAndWarningOrder()
    {
        var cache = shared.AcquireClean();
        var nounId = shared.NounId;
        var noun = Get<IPartOfSpeech>(cache, nounId);
        var wsVern = cache.DefaultVernWs;
        var wsAnal = cache.DefaultAnalWs;
        var parentClass = AddClass(cache, nounId, "P");
        var defaultX = AddClass(cache, nounId, "X");
        var defaultY = AddClass(cache, nounId, "Y");

        IPartOfSpeech subNoDefault = null!;
        IPartOfSpeech subX = null!;
        IPartOfSpeech subY = null!;
        var stemOps = new List<OperationEnvelope>();
        var existingNoDefaultEntries = new HashSet<Guid>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            noun.Name.set_String(wsAnal, "Noun");
            var posFactory = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>();
            subNoDefault = posFactory.Create();
            noun.SubPossibilitiesOS.Add(subNoDefault);
            subNoDefault.Name.set_String(wsAnal, "SubNoDefault");
            subX = posFactory.Create();
            noun.SubPossibilitiesOS.Add(subX);
            subX.Name.set_String(wsAnal, "SubX");
            subX.DefaultInflectionClassRA = Get<IMoInflClass>(cache, defaultX);
            subY = posFactory.Create();
            noun.SubPossibilitiesOS.Add(subY);
            subY.Name.set_String(wsAnal, "SubY");
            subY.DefaultInflectionClassRA = Get<IMoInflClass>(cache, defaultY);

            foreach (var stem in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances())
                if (stem.InflectionClassRA is null && stem.Owner is ILexEntry owner && stem.PartOfSpeechRA is { } pos &&
                    LexicalFormAuthoring.InCategoryOrAncestor(noun, pos))
                    existingNoDefaultEntries.Add(owner.Guid);

            var entryFactory = cache.ServiceLocator.GetInstance<ILexEntryFactory>();
            var stemMsaFactory = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>();
            var formFactory = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>();

            ILexEntry CreateStemEntry(string text, params IPartOfSpeech[] categories)
            {
                var entry = entryFactory.Create();
                var lexeme = formFactory.Create();
                entry.LexemeFormOA = lexeme;
                lexeme.Form.set_String(wsVern, text);
                foreach (var pos in categories)
                {
                    var msa = stemMsaFactory.Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = pos;
                    stemOps.Add(new OperationEnvelope(
                        CanonicalId.FromGuid(Guid.NewGuid()),
                        LexEntryMorphoSyntaxAnalysesOperationKinds.Create,
                        entityId: CanonicalId.FromGuid(msa.Guid)));
                }
                return entry;
            }

            // Duplicate stem MSAs on one entry must count once per distinct default bucket (or no-default bucket).
            CreateStemEntry("dup-sub", subNoDefault, subNoDefault);
            CreateStemEntry("dup-parent-and-sub", noun, subNoDefault);
            CreateStemEntry("dup-two-defaults", subX, subY);
            for (var i = 0; i < 150; i++)
                CreateStemEntry($"bulk-{i}", noun);
        });

        var restrictedEntries = new List<(Guid EntryGuid, string Affix)>();
        foreach (var label in new[] { "ni", "ku", "ma" })
        {
            var (entryId, _, formId) = AddPrefix(cache, label, nounId);
            ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(formId, [], [parentClass])));
            restrictedEntries.Add((entryId.ToGuid(), Get<ILexEntry>(cache, entryId).HeadWord.Text));
        }

        // An entry with one restricted and one unrestricted alternate form still serves unclassed stems.
        var (mixedEntryId, _, mixedFormId) = AddPrefix(cache, "unrestricted", nounId);
        ApplyDirect(cache, EditAffixInflectionClassesComposer.Build(cache, new(mixedFormId, [], [parentClass])));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var alt = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            Get<ILexEntry>(cache, mixedEntryId).AlternateFormsOS.Add(alt);
            alt.Form.set_String(wsVern, "unrestricted2");
        });

        var defaultOrder = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Where(stem => stem.PartOfSpeechRA is { } pos && stem.InflectionClassRA is null && stem.Owner is ILexEntry &&
                LexicalFormAuthoring.InCategoryOrAncestor(noun, pos))
            .Select(stem => stem.PartOfSpeechRA.DefaultInflectionClassRA?.Name.BestAnalysisAlternative.Text)
            .Where(name => name is not null)
            .Distinct()
            .ToArray();
        Assert.Equal(2, defaultOrder.Length);

        var effects = new List<SIL.Motif.Model.Effects.ExpectedEffect>();
        InflectionClassStrandWarnings.Append(cache, stemOps, effects);

        var expectedNoDefault = existingNoDefaultEntries.Count + 152;
        var orderedAffixes = restrictedEntries.OrderBy(item => item.EntryGuid).ToArray();
        var warnings = effects.Select(effect => effect.After["warning"]).ToArray();
        Assert.Equal(orderedAffixes.Length * 3, warnings.Length);
        for (var i = 0; i < orderedAffixes.Length; i++)
        {
            var affix = orderedAffixes[i].Affix;
            Assert.StartsWith($"{expectedNoDefault} unclassed stems of Noun cannot take {affix}:",
                warnings[i * 3], StringComparison.Ordinal);
            Assert.StartsWith($"default class {defaultOrder[0]} of Noun is outside P; 1 unclassed stems cannot take {affix}.",
                warnings[i * 3 + 1], StringComparison.Ordinal);
            Assert.StartsWith($"default class {defaultOrder[1]} of Noun is outside P; 1 unclassed stems cannot take {affix}.",
                warnings[i * 3 + 2], StringComparison.Ordinal);
        }
        Assert.All(warnings, warning => Assert.DoesNotContain("unrestricted", warning, StringComparison.Ordinal));
    }
}
