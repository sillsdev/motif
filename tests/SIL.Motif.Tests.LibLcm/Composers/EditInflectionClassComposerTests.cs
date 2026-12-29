using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Renaming and describing an inflection class in place while keeping its id, hierarchy and uses intact.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class EditInflectionClassComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _noun;
    private readonly CanonicalId _classId;
    private readonly CanonicalId _siblingId;
    private readonly CanonicalId _stemMsaId;

    public EditInflectionClassComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _noun = AddCategory(_cache, "Noun");

        var first = ApplyOps(_cache, AuthorInflectionClassComposer.Build(
            _cache, new(_noun, "Class A", Anal(_cache), "clA")));
        _classId = Created(first, PartOfSpeechInflectionClassesOperationKinds.Create);

        var second = ApplyOps(_cache, AuthorInflectionClassComposer.Build(
            _cache, new(_noun, "Class B", Anal(_cache), "clB")));
        _siblingId = Created(second, PartOfSpeechInflectionClassesOperationKinds.Create);

        var entry = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "ka", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "house", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _noun))));
        _stemMsaId = Created(entry, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            Get<IMoStemMsa>(_cache, _stemMsaId).InflectionClassRA = Get<IMoInflClass>(_cache, _classId);
        });
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void RenamingAndDescribingKeepsIdAndStemReference()
    {
        var ws = Anal(_cache);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = _classId.Value,
            ws,
            expectedName = "Class A",
            name = "Animate stems",
            abbreviation = "anim",
            description = "Animate noun stems taking the animate paradigm.",
        }));
        var intent = EditInflectionClassIntentParser.Parse(json.RootElement);
        var operations = EditInflectionClassComposer.Build(_cache, intent);

        Assert.Equal(3, operations.Count);
        Assert.Equal(MoInflClassNameOperationKinds.SetName, operations[0].Kind);
        Assert.Equal(MoInflClassAbbreviationOperationKinds.SetAbbreviation, operations[1].Kind);
        Assert.Equal(TextRichStringOperationKinds.Set, operations[2].Kind);
        Assert.All(operations, op => Assert.Equal(_classId, op.Target));

        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(3, dryRun.ExpectedEffects.Count);

        var related = EditInflectionClassComposer.ReadAffectedUsers(_cache, intent);
        Assert.Contains(related, item => item.Id == _stemMsaId.Value);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person);

        var inflClass = Get<IMoInflClass>(_cache, _classId);
        Assert.Equal("Animate stems".Normalize(NormalizationForm.FormD),
            inflClass.Name.get_String(_cache.DefaultAnalWs).Text.Normalize(NormalizationForm.FormD));
        Assert.Equal("anim".Normalize(NormalizationForm.FormD),
            inflClass.Abbreviation.get_String(_cache.DefaultAnalWs).Text.Normalize(NormalizationForm.FormD));
        Assert.Equal("Animate noun stems taking the animate paradigm.".Normalize(NormalizationForm.FormD),
            inflClass.Description.get_String(_cache.DefaultAnalWs).Text.Normalize(NormalizationForm.FormD));
        Assert.Equal(_classId.ToGuid(), Get<IMoStemMsa>(_cache, _stemMsaId).InflectionClassRA!.Guid);
    }

    [Fact]
    public void ClearingAbbreviationAndDescriptionRemovesThem()
    {
        var ws = Anal(_cache);
        ApplyOps(_cache, EditInflectionClassComposer.Build(_cache,
            new(_classId, ws, "Class A", Description: "Initial description.")));

        var ops = EditInflectionClassComposer.Build(_cache,
            new(_classId, ws, "Class A", Abbreviation: "", Description: ""));
        Assert.Equal(2, ops.Count);
        Assert.Equal(MoInflClassAbbreviationOperationKinds.ClearAbbreviation, ops[0].Kind);
        Assert.Equal(TextRichStringOperationKinds.Set, ops[1].Kind);

        ApplyOps(_cache, ops);
        var inflClass = Get<IMoInflClass>(_cache, _classId);
        Assert.True(string.IsNullOrEmpty(inflClass.Abbreviation.get_String(_cache.DefaultAnalWs)?.Text));
        Assert.True(string.IsNullOrEmpty(inflClass.Description.get_String(_cache.DefaultAnalWs)?.Text));
    }

    [Fact]
    public void UnchangedFieldsEmitNoOperations()
    {
        var ws = Anal(_cache);
        var ops = EditInflectionClassComposer.Build(_cache,
            new(_classId, ws, "Class A", Name: "Class A", Abbreviation: "clA", Description: ""));
        Assert.Empty(ops);
    }

    [Fact]
    public void StaleExpectedNameIsRefused()
    {
        var ws = Anal(_cache);
        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditInflectionClassComposer.Build(_cache, new(_classId, ws, "Wrong name", Name: "New")));
        Assert.Contains("not the expected 'Wrong name'", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateNameInSameCategoryIsRefused()
    {
        var ws = Anal(_cache);
        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditInflectionClassComposer.Build(_cache, new(_classId, ws, "Class A", Name: "Class B")));
        Assert.Contains("already named 'Class B'", failure.Message, StringComparison.Ordinal);
        Assert.Contains(_siblingId.Value, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParserRequiresAtLeastOneEditableFieldAndRejectsUnknownProperties()
    {
        using var empty = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = _classId.Value,
            ws = Anal(_cache),
            expectedName = "Class A",
        }));
        Assert.Throws<ContractParseException>(() => EditInflectionClassIntentParser.Parse(empty.RootElement));

        using var extra = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = _classId.Value,
            ws = Anal(_cache),
            expectedName = "Class A",
            name = "New",
            bogus = true,
        }));
        Assert.Throws<ContractParseException>(() => EditInflectionClassIntentParser.Parse(extra.RootElement));
    }

    [Fact]
    public void NonInflectionClassTargetIsRefused()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditInflectionClassComposer.Build(_cache, new(_noun, Anal(_cache), "Noun", Name: "Other")));
        Assert.Contains("EditInflectionClass", failure.Message, StringComparison.Ordinal);
    }
}
