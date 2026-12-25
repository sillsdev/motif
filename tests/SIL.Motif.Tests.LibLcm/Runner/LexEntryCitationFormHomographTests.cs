using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Runner;

/// <summary>
/// Dry Run previews homograph-number changes triggered by <c>setCitationForm</c> and <c>clearCitationForm</c>,
/// including when a mismatched <c>LanguageProject.HomographWs</c> causes unrelated entries to share the <c>???</c> key.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class LexEntryCitationFormHomographTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope SetCitationForm(CanonicalId entry, string ws, string text) =>
        new(CanonicalId.Mint(), LexEntryCitationFormOperationKinds.SetCitationForm, target: entry,
            after: JsonSerializer.SerializeToElement(new { ws, text }),
            rationale: "test set citation form");

    private static OperationEnvelope ClearCitationForm(CanonicalId entry, string ws) =>
        new(CanonicalId.Mint(), LexEntryCitationFormOperationKinds.ClearCitationForm, target: entry,
            after: JsonSerializer.SerializeToElement(new { ws }),
            rationale: "test clear citation form");

    [Fact]
    public void SetCitationForm_WithWrongHomographWs_DryRunReportsSpuriousHomographNumbers()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var analWs = Anal(cache);
        var verb = AddCategory(cache, "Verb");
        var first = AddStem(cache, "tama", verb).Entry;
        var second = AddStem(cache, "palo", verb).Entry;

        // Point HomographWs at the analysis WS so vernacular citation forms resolve to "???".
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.HomographWs = analWs;
            Get<ILexEntry>(cache, first).CitationForm.set_String(cache.DefaultVernWs, "tama");
        });
        Assert.Equal(0, Get<ILexEntry>(cache, first).HomographNumber);

        var proposal = Proposal([SetCitationForm(second, vernWs, "palo")]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, effect => effect.Preview is not null).Preview!.Value;

        var numbers = preview.GetProperty("homographNumbers").EnumerateArray().ToArray();
        var thisEntry = Assert.Single(numbers, n => n.GetProperty("isThisEntry").GetBoolean());
        Assert.Equal(second.Value, thisEntry.GetProperty("entry").GetString());
        Assert.Equal("???", thisEntry.GetProperty("form").GetString());
        Assert.Equal((0, 1), (thisEntry.GetProperty("before").GetInt32(), thisEntry.GetProperty("after").GetInt32()));
        Assert.Contains("???", preview.GetProperty("summary").GetString(), StringComparison.Ordinal);
        Assert.Contains("0 -> 1", preview.GetProperty("summary").GetString(), StringComparison.Ordinal);

        // Dry Run never mutates the live cache.
        Assert.Equal(0, Get<ILexEntry>(cache, first).HomographNumber);
        Assert.Equal(0, Get<ILexEntry>(cache, second).HomographNumber);
    }

    [Fact]
    public void SetCitationForm_WithMatchingHomographWs_DryRunReportsGenuineHomographNumbers()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var verb = AddCategory(cache, "Verb");
        var first = AddStem(cache, "kala", verb).Entry;
        var second = AddStem(cache, "mota", verb).Entry;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = vernWs);

        var proposal = Proposal([SetCitationForm(second, vernWs, "kala")]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, effect => effect.Preview is not null).Preview!.Value;

        var numbers = preview.GetProperty("homographNumbers").EnumerateArray().ToArray();
        Assert.Equal(2, numbers.Length);
        Assert.Contains(numbers, n => n.GetProperty("entry").GetString() == first.Value && n.GetProperty("after").GetInt32() == 1);
        Assert.Contains(numbers, n => n.GetProperty("entry").GetString() == second.Value && n.GetProperty("after").GetInt32() == 2);
    }

    [Fact]
    public void ClearCitationForm_DryRunReportsRenumberingWhenHomographSetShrinks()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var verb = AddCategory(cache, "Verb");
        var first = AddStem(cache, "daro", verb).Entry;
        var second = AddStem(cache, "sila", verb).Entry;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.HomographWs = vernWs;
            Get<ILexEntry>(cache, second).CitationForm.set_String(cache.DefaultVernWs, "daro");
        });
        Assert.Equal([1, 2], new[] { Get<ILexEntry>(cache, first).HomographNumber, Get<ILexEntry>(cache, second).HomographNumber });

        var proposal = Proposal([ClearCitationForm(second, vernWs)]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, effect => effect.Preview is not null).Preview!.Value;

        var numbers = preview.GetProperty("homographNumbers").EnumerateArray().ToArray();
        Assert.Equal(2, numbers.Length);
        Assert.Contains(numbers, n => n.GetProperty("entry").GetString() == first.Value &&
            n.GetProperty("before").GetInt32() == 1 && n.GetProperty("after").GetInt32() == 0);
        Assert.Contains(numbers, n => n.GetProperty("entry").GetString() == second.Value &&
            n.GetProperty("before").GetInt32() == 2 && n.GetProperty("after").GetInt32() == 0);

        // Live cache remains unchanged after Dry Run.
        Assert.Equal([1, 2], new[] { Get<ILexEntry>(cache, first).HomographNumber, Get<ILexEntry>(cache, second).HomographNumber });
    }

    [Fact]
    public void ClearCitationForm_RevertingToExistingHomographBucket_ReportsTrueBeforeNumbersAndPerEntryForm()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var verb = AddCategory(cache, "Verb");
        var pair1 = AddStem(cache, "noro", verb).Entry;
        var pair2 = AddStem(cache, "noro", verb).Entry;
        var mover = AddStem(cache, "noro", verb).Entry;
        var oldCit1 = AddStem(cache, "tulo", verb).Entry;
        var oldCit2 = AddStem(cache, "veko", verb).Entry;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.HomographWs = vernWs;
            Get<ILexEntry>(cache, mover).CitationForm.set_String(cache.DefaultVernWs, "tulo");
        });
        Assert.Equal([1, 2], new[] { Get<ILexEntry>(cache, pair1).HomographNumber, Get<ILexEntry>(cache, pair2).HomographNumber });
        Assert.Equal([1, 2], new[] { Get<ILexEntry>(cache, oldCit1).HomographNumber, Get<ILexEntry>(cache, mover).HomographNumber });
        Assert.Equal(0, Get<ILexEntry>(cache, oldCit2).HomographNumber);

        var proposal = Proposal([ClearCitationForm(mover, vernWs)]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, effect => effect.Preview is not null).Preview!.Value;

        var numbers = preview.GetProperty("homographNumbers").EnumerateArray().ToArray();
        // Existing 'noro' entries already had numbers 1 and 2, so they must never appear as 0 -> N diffs.
        foreach (var row in numbers)
        {
            var id = row.GetProperty("entry").GetString();
            var before = row.GetProperty("before").GetInt32();
            if (id == pair1.Value || id == pair2.Value)
                Assert.True(before > 0, $"Unchanged destination entry {id} reported false before={before}.");
            if (id == oldCit1.Value)
                Assert.Equal("tulo", row.GetProperty("form").GetString());
            if (id == mover.Value)
                Assert.Equal("noro", row.GetProperty("form").GetString());
        }
        Assert.Contains(numbers, n => n.GetProperty("entry").GetString() == oldCit1.Value &&
            n.GetProperty("before").GetInt32() == 1 && n.GetProperty("after").GetInt32() == 0);
        Assert.Contains(numbers, n => n.GetProperty("entry").GetString() == mover.Value &&
            n.GetProperty("before").GetInt32() == 2 && n.GetProperty("after").GetInt32() == 3);
    }

    [Fact]
    public void SetCitationForm_EnteringPreExistingQuestionMarkBucket_DoesNotEmitFalseZeroToN()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var analWs = Anal(cache);
        var verb = AddCategory(cache, "Verb");
        var existing1 = AddStem(cache, "rako", verb).Entry;
        var existing2 = AddStem(cache, "mira", verb).Entry;
        var incoming = AddStem(cache, "luno", verb).Entry;

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.HomographWs = analWs;
            Get<ILexEntry>(cache, existing1).CitationForm.set_String(cache.DefaultVernWs, "rako");
            Get<ILexEntry>(cache, existing2).CitationForm.set_String(cache.DefaultVernWs, "mira");
        });
        var beforeExisting1 = Get<ILexEntry>(cache, existing1).HomographNumber;
        var beforeExisting2 = Get<ILexEntry>(cache, existing2).HomographNumber;
        Assert.True(beforeExisting1 > 0 && beforeExisting2 > 0);

        var proposal = Proposal([SetCitationForm(incoming, vernWs, "luno")]);
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, effect => effect.Preview is not null).Preview!.Value;

        var numbers = preview.GetProperty("homographNumbers").EnumerateArray().ToArray();
        Assert.DoesNotContain(numbers, n => n.GetProperty("entry").GetString() == existing1.Value);
        Assert.DoesNotContain(numbers, n => n.GetProperty("entry").GetString() == existing2.Value);
        var thisEntry = Assert.Single(numbers, n => n.GetProperty("isThisEntry").GetBoolean());
        Assert.Equal(incoming.Value, thisEntry.GetProperty("entry").GetString());
        Assert.Equal("???", thisEntry.GetProperty("form").GetString());
        Assert.Equal(0, thisEntry.GetProperty("before").GetInt32());
        Assert.True(thisEntry.GetProperty("after").GetInt32() > 0);
    }
}
