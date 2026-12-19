using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>Verifies <see cref="SimultaneousFocusOverlap.ScreenRefuses"/> against the real PanGloss screen.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class SimultaneousFocusOverlapRealParserTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public void RealScreenAdmitsSameLengthSimultaneousGeminateRuleAndRefusesLengthChangingOne()
    {
        var sameLength = RunScreen(sameLength: true);
        Assert.Equal("built", sameLength.Status);
        Assert.Null(sameLength.Reason);

        var lengthChanging = RunScreen(sameLength: false);
        Assert.Equal("refused", lengthChanging.Status);
        Assert.Equal("construct.overlapping-simultaneous-multi-token-focus", lengthChanging.Reason);
    }

    private (string Status, string? Reason) RunScreen(bool sameLength)
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "a", "b");
        var phonemes = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC;
        var a = CanonicalId.FromGuid(phonemes.First(p => p.Name.BestVernacularAlternative.Text == "a").Guid);
        var b = CanonicalId.FromGuid(phonemes.First(p => p.Name.BestVernacularAlternative.Text == "b").Guid);

        var output = sameLength
            ? new[] { new PhonologicalRuleItem(Phoneme: b), new PhonologicalRuleItem(Phoneme: b) }
            : [new PhonologicalRuleItem(Phoneme: b)];
        var intent = new AuthorPhonologicalRuleIntent("geminate", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: a), new(Phoneme: a)], output, [], []);
        var ops = AuthorPhonologicalRuleComposer.Build(cache, intent);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var op in ops)
                OperationHandlerRegistry.Resolve(op.Kind, "real screen overlap probe").ApplyAndCaptureEffect(cache, op, []);
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var rule = Assert.IsAssignableFrom<IPhRegularRule>(Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRulesOS));
        Assert.Equal(!sameLength, SimultaneousFocusOverlap.ScreenRefuses(cache, intent));
        Assert.Equal(!sameLength, SimultaneousFocusOverlap.ScreenRefuses(cache, rule));

        using var temp = TestTempDirectory.Create("motif-overlap-screen-");
        var wordsPath = temp.Combine("words.tsv");
        var rowsPath = temp.Combine("rows.jsonl");
        var summaryPath = temp.Combine("summary.json");
        File.WriteAllText(wordsPath, "aa\t1\n");

        var executable = PanGlossExecutable.TryLocate() ?? throw new InvalidOperationException("PanGloss is not staged.");
        using var invoker = new PanGlossInvoker(executable);
        var outcome = invoker.RunAsync(
            new PanGlossRequest.Screen(cache.ProjectId.Path, wordsPath, null, rowsPath, summaryPath),
            "overlap-probe", CancellationToken.None).GetAwaiter().GetResult();
        Assert.IsType<PanGlossOutcome.Completed>(outcome);

        using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
        var build = summary.RootElement.GetProperty("build");
        return (
            build.GetProperty("status").GetString()!,
            build.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null);
    }
}
