using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>A Proposal applies after its own Dry Run even when the Dry Run carries advisory warnings.</summary>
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

        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", dryRunEffects: dryRun.ExpectedEffects);

        Assert.False(receipt.AlreadyApplied);
        Assert.Empty(cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC);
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
            ProposalApplier.Apply(cache, proposal, anchor, "tester", dryRunEffects: forged));

        Assert.Equal(PreconditionKind.EffectDrift, refusal.Kind);
        Assert.Contains($"kind '{first.Field}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("forged", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Dry Run", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Apply", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryWarningProducerIsListedInTheSharedFunction()
    {
        var runnerSource = Path.Combine(FindRepositoryRoot(), "src", "SIL.Motif.Runner");
        var shared = File.ReadAllText(Path.Combine(runnerSource, "Operations", "DryRunWarnings.cs"));
        var producers = DryRunWarnings.Producers.Select(type => type.Name).ToArray();
        var emitters = Directory.EnumerateFiles(runnerSource, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith("DryRunWarnings.cs", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("ExpectedEffect.WarningField", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(emitters);
        foreach (var path in emitters)
        {
            var text = File.ReadAllText(path);
            Assert.True(producers.Any(name => text.Contains("class " + name, StringComparison.Ordinal)),
                $"{Path.GetFileName(path)} emits Dry Run warnings but its class is not in DryRunWarnings.Producers.");
        }
        foreach (var name in producers)
            Assert.Contains(name + ".", shared, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "SIL.Motif.Runner"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
