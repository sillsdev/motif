using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class RemovedSegmentReadinessTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void ADiscussionJoinThatRemovesASegmentNeedsNoAssessment()
    {
        ICmPossibility item = null!;
        IStTxtPara first = null!, second = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var list = _cache.LangProject.LexDbOA.DomainTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            item = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(item);
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            first = Paragraph(text, "z", _cache.DefaultAnalWs);
            second = Paragraph(text, "w", _cache.DefaultAnalWs);
        });
        var payload = new TextParagraphsPayload("CmPossibility.Discussion", [Id(first)],
            [new TextParagraphChange(0, Id(first), "Normal", [new TextRun("zw", _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultAnalWs))])],
            [Id(second)], new Dictionary<string, TextParagraphExpected>
            {
                [Id(first)] = new("z", first.StyleName ?? "", TextParagraphsHandler.Digest(first)),
                [Id(second)] = new("w", second.StyleName ?? "", TextParagraphsHandler.Digest(second)),
            });
        var operation = new OperationEnvelope(CanonicalId.Mint(), TextParagraphsOperationKinds.Set, null,
            CanonicalId.FromGuid(item.Guid), payload.ToJson());

        var (proposal, effects) = DryRun(operation);

        Assert.Contains(effects, effect => effect.Field == "analysis/stTxtPara/removedSegments");
        Assert.NotNull(OperationParseImpact.ExemptionReasonFor(proposal, effects));
    }

    [Fact]
    public void ATextEditThatRemovesASegmentStillNeedsAnAssessment()
    {
        IStTxtPara paragraph = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var text = services.GetInstance<ITextFactory>().Create();
            text.ContentsOA = services.GetInstance<IStTextFactory>().Create();
            paragraph = Paragraph(text.ContentsOA, "Aa bb. Cc dd.", _cache.DefaultVernWs);
        });
        var operation = new OperationEnvelope(CanonicalId.Mint(), StTxtParaContentsOperationKinds.Set, null,
            CanonicalId.FromGuid(paragraph.Guid), JsonSerializer.SerializeToElement(new
            {
                ws = _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultVernWs),
                text = "Aa bb.",
            }));

        var (proposal, effects) = DryRun(operation);

        Assert.Contains(effects, effect => effect.Field == "analysis/stTxtPara/removedSegments");
        Assert.Null(OperationParseImpact.ExemptionReasonFor(proposal, effects));
    }

    private (Proposal, IReadOnlyList<ExpectedEffect>) DryRun(OperationEnvelope operation)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, [operation]);
        return (proposal, ScratchDryRun.Of(_cache, proposal).ExpectedEffects);
    }

    private IStTxtPara Paragraph(IStText text, string contents, int ws)
    {
        var paragraph = _cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
        text.ParagraphsOS.Add(paragraph);
        paragraph.Contents = TsStringUtils.MakeString(contents, ws);
        return paragraph;
    }

    private static string Id(ICmObject item) => CanonicalId.FromGuid(item.Guid).Value;

    private void NonUndo(Action action) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, action);
}
