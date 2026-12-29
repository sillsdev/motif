using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Dry Run and Apply share one execution and validation pass, producing identical warnings, refusals, and binding effects.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ApplyDryRunWarningParityTests(PristineProjectFixture pristine)
{
    private (LcmCache Cache, Proposal Proposal, CanonicalId Stem) Shape()
    {
        var cache = pristine.NewScratch();
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var old = AddInflectionClass(cache, noun, "A");
        var target = AddInflectionClass(cache, noun, "VS");
        var (_, prefixMsa, prefix) = AddInflectionalPrefix(cache, "ni", noun);
        AddStem(cache, "tata", noun);
        var (_, stemMsa, _) = AddStem(cache, "mama", noun, old);
        ApplyOps(cache, EditAffixInflectionClassesComposer.Build(cache, new(prefix, [], [old])));
        ApplyOps(cache, AuthorAdhocProhibitionComposer.Build(cache, new("morpheme", prefixMsa, [stemMsa], "anywhere")));
        var rule = cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Single();

        var operations = AuthorInflectionClassComposer.Build(cache, new(noun, "NEW", Anal(cache)))
            .Concat(EditStemInflectionClassComposer.Build(cache, new(stemMsa, old, target)))
            .Concat(DeleteAdhocProhibitionComposer.Build(cache, new(Id(rule), AdhocReferenceState.Read(rule))))
            .ToArray();
        return (cache, Proposal(operations), stemMsa);
    }

    [Fact]
    public void AStrandingDraftWithAnAdhocDeleteAppliesAfterItsOwnDryRun()
    {
        var (cache, proposal, _) = Shape();
        using var _ = cache;
        var dryRun = ScratchDryRun.Of(cache, proposal);
        Assert.Contains(dryRun.ExpectedEffects, effect =>
            effect.Field == ExpectedEffect.WarningField && effect.After["warning"].Contains("unclassed stems", StringComparison.Ordinal));

        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person, dryRunEffects: dryRun.ExpectedEffects);

        Assert.False(receipt.AlreadyApplied);
        Assert.Empty(cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC);
        Assert.Equal(Warnings(dryRun.ExpectedEffects), Warnings(receipt.ActualEffects));
        Assert.Equal(dryRun.EffectDigest, receipt.EffectDigest);
    }

    [Fact]
    public void ACompoundRuleDeleteDraftEmitsIdenticalPreSnapshotWarningsOnDryRunAndApply()
    {
        using var cache = pristine.NewScratch();
        var noun = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        IMoEndoCompound rule = null!;
        IMoMorphAdhocProhib prohibition = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            rule = services.GetInstance<IMoEndoCompoundFactory>().Create();
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "N+N");
            rule.LeftMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
            rule.RightMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
            rule.OverridingMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
            rule.LeftMsaOA.PartOfSpeechRA = noun;
            rule.RightMsaOA.PartOfSpeechRA = noun;
            prohibition = services.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstMorphemeRA = rule.LeftMsaOA;
        });
        var proposal = Proposal(DeleteCompoundRuleComposer.Build(cache, new(Id(rule), "N+N")));

        var dryRun = ScratchDryRun.Of(cache, proposal);
        var warning = Assert.Single(Warnings(dryRun.ExpectedEffects));
        Assert.Contains("Deleting compound rule 'N+N'", warning, StringComparison.Ordinal);

        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person, dryRunEffects: dryRun.ExpectedEffects);
        Assert.Equal(Warnings(dryRun.ExpectedEffects), Warnings(receipt.ActualEffects));
        Assert.Equal(dryRun.EffectDigest, receipt.EffectDigest);
        Assert.Empty(cache.LangProject.MorphologicalDataOA.CompoundRulesOS);
    }

    [Fact]
    public void ApplyRefusesToRemoveAnObjectThatDryRunDidNotBind()
    {
        var (cache, proposal, _) = Shape();
        using var _ = cache;
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var victim = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId);

        ProposalApplier.BeforeRemovalCheckForTest.Value = live =>
            live.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(victim.Guid).Delete();
        try
        {
            var refusal = Assert.Throws<PreconditionRefusal>(() =>
                ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person, dryRunEffects: dryRun.ExpectedEffects));
            Assert.Equal(PreconditionKind.UnlistedRemoval, refusal.Kind);
        }
        finally
        {
            ProposalApplier.BeforeRemovalCheckForTest.Value = null;
        }

        Assert.True(cache.ServiceLocator.ObjectRepository.IsValidObjectId(victim.Guid));
    }

    [Fact]
    public void ARealEffectDriftIsRefusedNamingTheDifferingEffect()
    {
        var (cache, proposal, _) = Shape();
        using var _ = cache;
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var first = dryRun.ExpectedEffects.First(effect => effect.Field != ExpectedEffect.WarningField);
        var forged = dryRun.ExpectedEffects.Select(effect => ReferenceEquals(effect, first)
            ? effect with { After = new Dictionary<string, string> { ["x"] = "forged" } } : effect).ToArray();
        var anchor = dryRun.Anchor with { EffectDigest = ExpectedEffectSetDigest.Compute(forged) };

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(cache, proposal, anchor, "tester", "", ApplyModes.Person, dryRunEffects: forged));

        Assert.Equal(PreconditionKind.EffectDrift, refusal.Kind);
        Assert.Contains($"kind '{first.Field}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("forged", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Dry Run", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Apply", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryWarningProducerIsCalledByTheSharedExecutionPass()
    {
        var source = Path.Combine(FindRepositoryRoot(), "src");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (path, File.ReadAllText(path))).ToArray();

        Assert.Empty(Violations(files));
        Assert.Contains(files, file => file.path.EndsWith("ProposalExecutionPass.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEmitterOutsideTheSharedPassIsReported()
    {
        const string Shared = "internal static class ProposalExecutionPass { static void Execute() { GoodWarnings.Append(); } }";
        (string, string) Shared1 = ("src/SIL.Motif.Runner/Execution/ProposalExecutionPass.cs", Shared);
        (string, string) Good = ("src/A/GoodWarnings.cs",
            "class GoodWarnings { void F() { effects.Add(new(id, ExpectedEffect.WarningField, a, b)); } }");
        (string, string) DryRunner = ("src/SIL.Motif.Runner/DryRun/ProposalDryRunner.cs",
            "class ProposalDryRunner { void Run() { ProposalExecutionPass.Execute(); } }");
        (string, string) Applier = ("src/SIL.Motif.Runner/Apply/ProposalApplier.cs",
            "class ProposalApplier { void Apply() { ProposalExecutionPass.Execute(); } }");

        Assert.Empty(Violations([Shared1, Good, DryRunner, Applier]));
        Assert.NotEmpty(Violations([Shared1, Good, DryRunner, Applier, ("src/SIL.Motif.Projection/Other.cs",
            "class OtherWarnings { void F() { effects.Add(new(id, ExpectedEffect.WarningField, a, b)); } }")]));
        Assert.NotEmpty(Violations([Shared1, Good, DryRunner, Applier, ("src/B/Literal.cs", "var x = \"dryRunWarning\";")]));
        Assert.NotEmpty(Violations([Shared1, DryRunner, Applier, ("src/A/GoodWarnings.cs",
            "class GoodWarningsX { void F() { effects.Add(new(id, ExpectedEffect.WarningField, a, b)); } }")]));
        Assert.NotEmpty(Violations([("src/SIL.Motif.Runner/Execution/ProposalExecutionPass.cs",
            "// GoodWarnings.Append(cache);\nclass ProposalExecutionPass { }"), Good, DryRunner, Applier]));
        Assert.NotEmpty(Violations([Shared1, Good, DryRunner, ("src/SIL.Motif.Runner/Apply/ProposalApplier.cs",
            "class ProposalApplier { void Apply() { DeferredWrites.Begin(cache); } }")]));
    }

    private static string[] Warnings(IEnumerable<ExpectedEffect> effects) =>
        effects.Where(effect => effect.Field == ExpectedEffect.WarningField).Select(effect => effect.After["warning"]).ToArray();

    private static string StripComments(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"/\*.*?\*/|//[^\r\n]*", "",
            System.Text.RegularExpressions.RegexOptions.Singleline);

    private static readonly string[] PassOnlyCalls =
    [
        "DeferredWrites.Begin(",
        "OperationEffectCapture.Apply(",
        "AffixProcessSemanticValidator.",
        "RuleContextSemanticValidator.",
        "InflectionRegionSemanticValidator.",
        "LexicalFormSemanticValidator.",
        "InflFeatsSemanticValidator.",
        "AffixProcessSnapshots.",
        "PhonologicalRuleTextEffects.",
        "RemovedSegmentEffects.",
    ];

    private static IReadOnlyList<string> Violations(IEnumerable<(string Path, string Text)> files)
    {
        var found = new List<string>();
        var all = files.Select(file => (file.Path, Code: StripComments(file.Text))).ToArray();
        var shared = all.Where(file => file.Path.EndsWith("ProposalExecutionPass.cs", StringComparison.Ordinal))
            .Select(file => file.Code).SingleOrDefault() ?? "";
        foreach (var (path, code) in all)
        {
            if (code.Contains("\"dryRunWarning\"", StringComparison.Ordinal) && !path.EndsWith("ExpectedEffect.cs", StringComparison.Ordinal))
                found.Add($"{path} spells the warning field instead of using ExpectedEffect.WarningField");
            var emits = System.Text.RegularExpressions.Regex.IsMatch(code, @"new\s*(ExpectedEffect)?\s*\([^;]*?\bWarningField\b",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (emits)
            {
                var classes = System.Text.RegularExpressions.Regex.Matches(code, @"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b")
                    .Select(match => match.Groups[1].Value).ToArray();
                if (!classes.Any(name => System.Text.RegularExpressions.Regex.IsMatch(shared, $@"\b{name}\s*\.\s*\w+\s*\(")))
                    found.Add($"{path} emits warnings but ProposalExecutionPass does not call any class in it");
            }
            if (path.EndsWith("ProposalDryRunner.cs", StringComparison.Ordinal) || path.EndsWith("ProposalApplier.cs", StringComparison.Ordinal))
            {
                if (!code.Contains("ProposalExecutionPass.Execute(", StringComparison.Ordinal))
                    found.Add($"{path} does not run ProposalExecutionPass.Execute");
                foreach (var call in PassOnlyCalls)
                    if (code.Contains(call, StringComparison.Ordinal) &&
                        !(path.EndsWith("ProposalDryRunner.cs", StringComparison.Ordinal) && call == "OperationEffectCapture.Apply(" &&
                          code.Contains("prerequisite Dry Run preparation", StringComparison.Ordinal)) &&
                        !(path.EndsWith("ProposalDryRunner.cs", StringComparison.Ordinal) && call == "DeferredWrites.Begin(" &&
                          code.Contains("prerequisite Dry Run preparation", StringComparison.Ordinal)))
                        found.Add($"{path} calls {call} directly instead of through ProposalExecutionPass");
            }
        }
        return found;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "SIL.Motif.Runner"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
