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

        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person, dryRunEffects: dryRun.ExpectedEffects);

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
            ProposalApplier.Apply(cache, proposal, anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person, dryRunEffects: forged));

        Assert.Equal(PreconditionKind.EffectDrift, refusal.Kind);
        Assert.Contains($"kind '{first.Field}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("forged", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Dry Run", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Apply", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryWarningProducerIsListedInTheSharedFunction()
    {
        var source = Path.Combine(FindRepositoryRoot(), "src");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (path, File.ReadAllText(path))).ToArray();

        Assert.Empty(Violations(files, DryRunWarnings.Producers.Select(type => type.Name).ToArray()));
        Assert.Contains(files, file => file.path.EndsWith("DryRunWarnings.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEmitterOutsideTheProducerListIsReported()
    {
        var producers = new[] { "GoodWarnings" };
        const string Shared = "internal static class DryRunWarnings { static void Append() { GoodWarnings.Append(); } }";
        (string, string) Shared1 = ("src/SIL.Motif.Runner/Operations/DryRunWarnings.cs", Shared);
        (string, string) Good = ("src/A/GoodWarnings.cs",
            "class GoodWarnings { void F() { effects.Add(new(id, ExpectedEffect.WarningField, a, b)); } }");

        Assert.Empty(Violations([Shared1, Good], producers));
        Assert.NotEmpty(Violations([Shared1, Good, ("src/SIL.Motif.Projection/Other.cs",
            "class OtherWarnings { void F() { effects.Add(new(id, ExpectedEffect.WarningField, a, b)); } }")], producers));
        Assert.NotEmpty(Violations([Shared1, Good, ("src/B/Literal.cs", "var x = \"dryRunWarning\";")], producers));
        Assert.NotEmpty(Violations([Shared1, ("src/A/GoodWarnings.cs",
            "class GoodWarningsX { void F() { effects.Add(new(id, ExpectedEffect.WarningField, a, b)); } }")], producers));
        Assert.NotEmpty(Violations([("src/SIL.Motif.Runner/Operations/DryRunWarnings.cs",
            "// GoodWarnings.Append(cache);\nclass DryRunWarnings { }"), Good], producers));
    }

    private static string StripComments(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"/\*.*?\*/|//[^\r\n]*", "",
            System.Text.RegularExpressions.RegexOptions.Singleline);

    private static IReadOnlyList<string> Violations(IEnumerable<(string Path, string Text)> files, IReadOnlyList<string> producers)
    {
        var found = new List<string>();
        var all = files.Select(file => (file.Path, Code: StripComments(file.Text))).ToArray();
        var shared = all.Where(file => file.Path.EndsWith("DryRunWarnings.cs", StringComparison.Ordinal)).Select(file => file.Code).SingleOrDefault() ?? "";
        foreach (var (path, code) in all)
        {
            if (code.Contains("\"dryRunWarning\"", StringComparison.Ordinal) && !path.EndsWith("ExpectedEffect.cs", StringComparison.Ordinal))
                found.Add($"{path} spells the warning field instead of using ExpectedEffect.WarningField");
            var emits = System.Text.RegularExpressions.Regex.IsMatch(code, @"new\s*(ExpectedEffect)?\s*\([^;]*?\bWarningField\b",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (emits && !producers.Any(name => System.Text.RegularExpressions.Regex.IsMatch(code, $@"\bclass\s+{name}\b")))
                found.Add($"{path} emits Dry Run warnings but no class in it is in DryRunWarnings.Producers");
        }
        foreach (var name in producers)
            if (!System.Text.RegularExpressions.Regex.IsMatch(shared, $@"\b{name}\s*\.\s*\w+\s*\("))
                found.Add($"DryRunWarnings does not call {name}");
        return found;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "SIL.Motif.Runner"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
