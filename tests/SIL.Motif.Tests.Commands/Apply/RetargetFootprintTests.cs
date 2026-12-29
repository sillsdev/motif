using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Retirement;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Apply;

public sealed class RetargetFootprintTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    [Fact]
    public void AFootprintOfManyRetargetsScansTheProjectOncePerRetiredSet()
    {
        var (path, proposal) = LargeLaneProposal.Build(pristine, new(0, 0, 0, Retargets: 200, Judgments: 0));
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var scans = new List<string>();
        RetargetReadScope.ScannedForTest.Value = scans.Add;

        FootprintProbe.ComputeCurrentFootprintDigest(cache, proposal);

        // 200 retargets of two retired forms: one census for each, and one pass over the Texts.
        Assert.Equal(2, scans.Count(scan => scan == "census"));
        Assert.Equal(1, scans.Count(scan => scan == "text-uses"));
    }

    [Fact]
    public void ScopedRetargetReadsAreByteForByteTheUnscopedOnes()
    {
        var (path, proposal) = LargeLaneProposal.Build(pristine, new(0, 0, 0, Retargets: 100, Judgments: 0));
        using var cache = new FwDataProjectLoader().LoadCache(path);
        var retargets = proposal.Operations
            .Where(operation => operation.Kind == AllomorphRetargetOperationKinds.SetBundleMorph).ToArray();
        PutAWordInAText(cache, retargets[0]);
        string Read() => JsonSerializer.Serialize(retargets.SelectMany(operation => OperationEffectCapture.ReadFootprint(
            OperationHandlerRegistry.Resolve(operation.Kind, "test"), cache, operation)).ToArray());

        var unscoped = Read();
        using var scope = RetargetReadScope.Open();

        Assert.Equal(unscoped, Read());
    }

    private void PutAWordInAText(LcmCache cache, OperationEnvelope retarget)
    {
        var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleRepository>().GetObject(retarget.Target!.Value.ToGuid());
        var text = SeededProject.SeedText(cache, pristine.Seed);
        var segment = cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(text.SecondSegmentId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => segment.AnalysesRS.Add((IWfiAnalysis)bundle.Owner));
    }
}
