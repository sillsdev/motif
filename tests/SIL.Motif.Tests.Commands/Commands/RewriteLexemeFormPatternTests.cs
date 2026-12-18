using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class RewriteLexemeFormPatternTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Verb = "compose-rewrite-lexeme-form";
    private const string Marked = " ** (w)";

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private sealed record World(string Path, string Ws, EmptySenseSeed[] Seeds);

    private World Seed(params (string Form, string? Gloss)[] forms) => Seed(null, forms);

    private World Seed(Action<LcmCache>? extra, params (string Form, string? Gloss)[] forms)
    {
        using var cache = pristine.NewScratch();
        var seeds = forms.Select(item => EmptySenseSeed.Add(cache, item.Form, item.Gloss)).ToArray();
        extra?.Invoke(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id, seeds);
    }

    private static CommandOutcome<ComposedOperationsResponse> Compose(World world, string draft, object intent) =>
        ProposalCommands.ComposeIntent(new(world.Path, Version, draft, Verb, Json(intent)), TestActors.Person);

    private static Proposal Final(World world, string draft)
    {
        Assert.True(DraftRationale.Write(world.Path, Version, draft, "Remove the legacy marker.").Succeeded);
        var finalized = ProposalCommands.Finalize(new(world.Path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return ProjectStoreCommand.Run<Proposal>(world.Path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!))).Value!;
    }

    private static string[] FinalTexts(World world, string draft) =>
        [.. Final(world, draft).Operations.Where(op => op.Kind == MoFormFormOperationKinds.SetForm)
            .Select(op => op.After!.Value.GetProperty("text").GetString()!).Order(StringComparer.Ordinal)];

    // Adds a glossed entry: a stem or an affix, with its lexeme form missing or its form unset.
    private static void AddRaw(LcmCache cache, string? form, Guid? morphType = null, bool lexemeForm = true)
    {
        var services = cache.ServiceLocator;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            if (lexemeForm)
            {
                IMoForm moForm = morphType is null
                    ? services.GetInstance<IMoStemAllomorphFactory>().Create()
                    : services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = moForm;
                moForm.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(morphType ?? MoMorphTypeTags.kguidMorphStem);
                if (form is not null) moForm.Form.set_String(cache.DefaultVernWs, form);
            }
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.Gloss.set_String(cache.DefaultAnalWs, "strip");
        });
    }

    private static (string Before, string After)[] DryRunPairs(World world, Proposal proposal)
    {
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(world.Path), "pairs");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        return [.. dry.ExpectedEffects.Select(effect => (string.Join("|", effect.Before.Values), string.Join("|", effect.After.Values)))
            .OrderBy(pair => pair.Item1, StringComparer.Ordinal)];
    }

    private static object Strip(World world, string where = "gloss is \"strip\"") =>
        new { where, writingSystem = world.Ws, pattern = @" \*\* \(w\)$", replacement = "" };

    [Fact]
    public void AWhereSelectsEntriesAndEachEditIsGuardedByTheFormItHoldsNow()
    {
        var world = Seed(("ba" + Marked, "strip"), ("da" + Marked, "strip"), ("ga" + Marked, "keep"), ("ka", "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Strip marks"), TestActors.Person).Succeeded);

        var staged = Compose(world, "d", Strip(world));

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(2, staged.Value!.Operations.Count(op => op.Kind == MoFormFormOperationKinds.SetForm));
        Assert.Equal(["ba", "da"], FinalTexts(world, "d"));

        var intent = RewriteLexemeFormIntentParser.Parse(JsonSerializer.SerializeToElement(Strip(world)));
        var ids = world.Seeds.Select(seed => CanonicalId.FromGuid(seed.EntryId)).ToArray();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(world.Path);
        var rewrites = LexemeFormPatternExpander.Expand(cache, intent.Pattern!, ids);
        Assert.Equal(3, rewrites.Count);
        Assert.All(rewrites, rewrite => Assert.EndsWith(Marked, rewrite.ExpectedForm, StringComparison.Ordinal));
    }

    [Fact]
    public void TheDryRunListsExactlyTheChangedPairs()
    {
        var world = Seed(("ba" + Marked, "strip"), ("da" + Marked, "strip"), ("ga" + Marked, "keep"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Strip marks"), TestActors.Person).Succeeded);
        Assert.True(Compose(world, "d", Strip(world)).Succeeded);

        var pairs = DryRunPairs(world, Final(world, "d"));

        Assert.Equal([("ba" + Marked, "ba"), ("da" + Marked, "da")], pairs);
    }

    [Fact]
    public void AFormChangedAfterTheDryRunIsRefusedAtApply()
    {
        var world = Seed(("ba" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Strip marks"), TestActors.Person).Succeeded);
        Assert.True(Compose(world, "d", Strip(world)).Succeeded);
        var proposal = Final(world, "d");
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(world.Path), "drift");
        var dry = ProposalDryRunner.Run(scratch, proposal);

        using var live = new FwDataProjectLoader().LoadScratchCopy(world.Path);
        var entry = live.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(world.Seeds[0].EntryId);
        NonUndoableUnitOfWorkHelper.Do(live.ActionHandlerAccessor, () =>
            entry.LexemeFormOA.Form.set_String(live.DefaultVernWs, "changed behind the draft"));

        var refused = Assert.Throws<PreconditionRefusal>(() => ProposalApplier.Apply(live, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        Assert.Equal(RefusalCodes.ApplyPreconditionFailed, refused.Code);
    }

    [Fact]
    public void EntriesWithoutAFormInTheWritingSystemAreSkippedAndHomographsAreAllRewritten()
    {
        var world = Seed(cache =>
        {
            AddRaw(cache, null, lexemeForm: false);
            AddRaw(cache, null);
            AddRaw(cache, "-ka" + Marked, MoMorphTypeTags.kguidMorphSuffix);
        }, ("ba" + Marked, "strip"), ("ba" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Skips"), TestActors.Person).Succeeded);

        var staged = Compose(world, "d", Strip(world));

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Equal(["-ka", "ba", "ba"], FinalTexts(world, "d"));
    }

    [Fact]
    public void ADollarGroupInTheReplacementIsExpanded()
    {
        var world = Seed(("ba" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Group"), TestActors.Person).Succeeded);

        Assert.True(Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "^(b)(a).*$", replacement = "$2$1" }).Succeeded);

        Assert.Equal(["ab"], FinalTexts(world, "d"));
    }

    [Fact]
    public void AFormThatOnlyNeedsNfcIsNotStaged()
    {
        var world = Seed(("e\u0301a", "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Nfc only"), TestActors.Person).Succeeded);

        var refused = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "a$", replacement = "a" });

        Assert.Equal(RefusalCodes.RewriteLexemeFormPatternMatchesNothing, refused.Refusal!.Code);
    }

    [Fact]
    public void ASlowPatternRefusesTheWholeBatchNamingTheForm()
    {
        var world = Seed(("ba", "strip"), (new string('a', 40) + "b", "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Slow"), TestActors.Person).Succeeded);

        var refused = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "^(a+)+$", replacement = "x" });

        Assert.Equal(RefusalCodes.RewriteLexemeFormPatternTimeout, refused.Refusal!.Code);
        Assert.Contains(new string('a', 40) + "b", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was staged", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryBlankedFormIsReportedOnceWithTheCount()
    {
        var world = Seed(Enumerable.Range(0, 12).Select(i => ($"zz{i}", (string?)"strip")).Append(("ok", "strip")).ToArray());
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Blank"), TestActors.Person).Succeeded);

        var refused = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "^zz\\d+$", replacement = "" });

        Assert.Equal(RefusalCodes.RewriteLexemeFormEmptyForm, refused.Refusal!.Code);
        Assert.Contains("12 lexeme form(s)", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("and 2 more", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABadRequestIsRefusedWithACodeAndANextStep()
    {
        var world = Seed(("ba" + Marked, "strip"), ("xa", "other"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Refusals"), TestActors.Person).Succeeded);
        var entry = new { entryGuid = CanonicalId.FromGuid(world.Seeds[0].EntryId).Value, writingSystem = world.Ws, expectedForm = "ba" + Marked, newForm = "ba" };

        void Refused(object intent, string code, string? factContains = null)
        {
            var outcome = Compose(world, "d", intent);
            Assert.False(outcome.Succeeded);
            Assert.Equal(code, outcome.Refusal!.Code);
            Assert.True(RefusalCatalog.Specs[code].Next is not null);
            if (factContains is not null) Assert.Contains(factContains, outcome.Refusal.Facts["next"], StringComparison.Ordinal);
        }

        Refused(new { entries = new[] { entry }, where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "a", replacement = "b" },
            RefusalCodes.RewriteLexemeFormChooseOne);
        Refused(new { setEmptyCitationForm = true }, RefusalCodes.RewriteLexemeFormChooseOne);
        Refused(new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "(unclosed", replacement = "" },
            RefusalCodes.RewriteLexemeFormPatternInvalid);
        Refused(new { where = "nonsense is \"x\"", writingSystem = world.Ws, pattern = "a", replacement = "b" },
            RefusalCodes.RewriteLexemeFormWhereInvalid);
        Refused(new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = "zzz", replacement = "" },
            RefusalCodes.RewriteLexemeFormPatternMatchesNothing, "motif query entries");
        Refused(new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = ".*", replacement = "" },
            RefusalCodes.RewriteLexemeFormEmptyForm);
    }

    [Fact]
    public void FormsAreMatchedAndWrittenInNfc()
    {
        var decomposed = "éba" + Marked;
        var world = Seed((decomposed, "strip"), ("öka" + Marked, "strip"));
        Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Nfc"), TestActors.Person).Succeeded);

        var staged = Compose(world, "d", new { where = "gloss is \"strip\"", writingSystem = world.Ws, pattern = @"éba \*\* \(w\)$|ö", replacement = "X" });

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var texts = FinalTexts(world, "d");
        Assert.Equal(["X", "Xka ** (w)"], texts);
        Assert.All(texts, text => Assert.True(text.IsNormalized(System.Text.NormalizationForm.FormC)));
    }

    [Fact]
    public void ThirteenHundredEntriesAreRewrittenAndTheDryRunListsEveryPair()
    {
        long StagingBytes(int count, int stripped, out World world, out CommandOutcome<ComposedOperationsResponse> staged)
        {
            world = Seed(Enumerable.Range(0, count).Select(i => ($"w{i}" + Marked, (string?)(i < stripped ? "strip" : "keep"))).ToArray());
            Assert.True(ProposalCommands.New(new(world.Path, Version, "d", "Many"), TestActors.Person).Succeeded);
            var owned = world;
            // The caller's thread does the staging; other threads would only add to the count.
            var (result, bytes) = WorkBudget.Measure(() => Compose(owned, "d", Strip(owned)));
            staged = result;
            return bytes;
        }
        var smallBytes = StagingBytes(350, 336, out _, out _);
        var allocated = StagingBytes(1400, 1343, out var world, out var staged);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var proposal = Final(world, "d");
        Assert.Equal(1343, proposal.Operations.Count(op => op.Kind == MoFormFormOperationKinds.SetForm));
        // A quadratic rewrite grows 16 times for 4 times the entries; linear allows 6.
        WorkBudget.AssertGrowth(smallBytes, 350, allocated, 1400, "staging the rewrite");
        var pairs = DryRunPairs(world, proposal);
        Assert.Equal(1343, pairs.Length);
        Assert.All(pairs, pair => Assert.Equal(pair.Before[..^Marked.Length], pair.After));
    }
}
