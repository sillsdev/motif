using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class SetCatalogSourceIdComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void SetsAndClearsCatalogSourceIdOnAllFiveSupportedRecordTypes()
    {
        IPartOfSpeech pos = null!;
        IFsComplexFeature complex = null!;
        IFsFeatStrucType featStrucType = null!;
        IFsClosedFeature closed = null!;
        IFsSymFeatVal symVal = null!;

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var posList = _cache.LangProject.PartsOfSpeechOA ??=
                _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            pos = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), posList);

            var sys = _cache.LangProject.MsFeatureSystemOA ??=
                _cache.ServiceLocator.GetInstance<IFsFeatureSystemFactory>().Create();
            complex = _cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            sys.FeaturesOC.Add(complex);

            featStrucType = _cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
            sys.TypesOC.Add(featStrucType);

            closed = _cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            sys.FeaturesOC.Add(closed);

            symVal = _cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            closed.ValuesOC.Add(symVal);
        });

        var cases = new (ICmObject Target, string Tag, string? ClearWith)[]
        {
            (pos, "Verb", null),
            (complex, "cSubjAgr", ""),
            (featStrucType, "tSubjAgr", null),
            (closed, "fBantuClass", "   "),
            (symVal, "v1sg", null),
        };

        foreach (var (target, tag, clearWith) in cases)
        {
            var id = CanonicalId.FromGuid(target.Guid);
            var setOps = SetCatalogSourceIdComposer.Build(_cache, new(id, tag));
            Assert.Single(setOps);
            Assert.Equal(CatalogSourceIdOperationKinds.Set, setOps[0].Kind);

            var dryRun = ScratchDryRun.Of(_cache, new Proposal(
                new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, setOps));
            var effect = Assert.Single(dryRun.ExpectedEffects);
            Assert.Equal(SnapshotFields.CatalogSourceId, effect.Field);
            Assert.Empty(effect.Before);
            Assert.Equal(tag, effect.After["catalogSourceId"]);

            SoundSystemComposerTests.Execute(_cache, setOps);
            Assert.Equal(tag, CatalogSourceIdAccess.Read(target));

            // Idempotent no-op when setting the same value again.
            Assert.Empty(SetCatalogSourceIdComposer.Build(_cache, new(id, tag)));

            // Clear via null or empty/whitespace string.
            var clearOps = SetCatalogSourceIdComposer.Build(_cache, new(id, clearWith));
            Assert.Single(clearOps);
            Assert.Equal(CatalogSourceIdOperationKinds.Clear, clearOps[0].Kind);

            SoundSystemComposerTests.Execute(_cache, clearOps);
            Assert.Equal(string.Empty, CatalogSourceIdAccess.Read(target));

            // Idempotent no-op when clearing an already empty value.
            Assert.Empty(SetCatalogSourceIdComposer.Build(_cache, new(id, null)));
        }
    }

    [Fact]
    public void DryRunAndApplyThenUndoRoundTrip()
    {
        IPartOfSpeech pos = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var posList = _cache.LangProject.PartsOfSpeechOA ??=
                _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            pos = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), posList);
        });

        var ops = SetCatalogSourceIdComposer.Build(_cache, new(CanonicalId.FromGuid(pos.Guid), "Noun"));
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, ops);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(string.Empty, pos.CatalogSourceId ?? string.Empty);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal("Noun", pos.CatalogSourceId);

        _cache.ActionHandlerAccessor.Undo();
        Assert.Equal(string.Empty, pos.CatalogSourceId ?? string.Empty);
    }

    [Fact]
    public void UnknownTargetGuidIsRefusedWithInvalidArgument()
    {
        var missing = CanonicalId.Mint();
        var refusal = Assert.Throws<CatalogSourceIdRefusal>(() =>
            SetCatalogSourceIdComposer.Build(_cache, new(missing, "Verb")));

        Assert.Equal(RefusalCodes.CatalogSourceIdInvalidTarget, refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
    }

    [Fact]
    public void UnsupportedTargetClassIsRefusedWithInvalidArgument()
    {
        var target = CanonicalId.FromGuid(_cache.LangProject.Guid);
        var refusal = Assert.Throws<CatalogSourceIdRefusal>(() =>
            SetCatalogSourceIdComposer.Build(_cache, new(target, "Verb")));

        Assert.Equal(RefusalCodes.CatalogSourceIdInvalidTarget, refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("LangProject", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"target\":\"00000000-0000-0000-0000-000000000001\",\"catalogSourceId\":\"Verb\"}", "Verb")]
    [InlineData("{\"target\":\"00000000-0000-0000-0000-000000000001\",\"catalogSourceId\":\"\"}", "")]
    [InlineData("{\"target\":\"00000000-0000-0000-0000-000000000001\",\"catalogSourceId\":null}", null)]
    public void ParserReadsStringEmptyAndNull(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        var intent = SetCatalogSourceIdIntentParser.Parse(document.RootElement);
        Assert.Equal(expected, intent.CatalogSourceId);
    }

    [Theory]
    [InlineData("{\"target\":\"00000000-0000-0000-0000-000000000001\"}")]
    [InlineData("{\"target\":\"00000000-0000-0000-0000-000000000001\",\"catalogSourceId\":123}")]
    [InlineData("{\"target\":\"00000000-0000-0000-0000-000000000001\",\"catalogSourceId\":\"Verb\",\"extra\":true}")]
    public void ParserRejectsInvalidShapes(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ContractParseException>(() => SetCatalogSourceIdIntentParser.Parse(document.RootElement));
    }

    [Fact]
    public void SetPayloadRejectsBlankString()
    {
        using var document = JsonDocument.Parse("{\"value\":\"   \"}");
        Assert.Throws<ContractParseException>(() => CatalogSourceIdPayload.ParseSet(document.RootElement));
    }
}
