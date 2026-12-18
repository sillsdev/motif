using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Converters;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>Transduction fills a second writing system from the first once, counts what it did, and never overwrites by default.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class TransduceFormsTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly List<LcmCache> _caches = [];

    public void Dispose()
    {
        foreach (var cache in _caches.Where(cache => !cache.IsDisposed)) cache.Dispose();
    }

    [Fact]
    public void EveryFormWithSourceTextIsFilledOnceAndAnApplyStoresIt()
    {
        var (cache, from) = ProjectWithTarget();
        var expected = cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances()
            .Count(form => !string.IsNullOrEmpty(form.Form.get_String(cache.WritingSystemFactory.GetWsFromStr(from)).Text));
        Assert.True(expected > 0, "the sample project has lexeme forms to convert");

        var intent = new TransduceFormsIntent(from, "ta-Latn", "test-upper", false);
        var plan = TransduceFormsComposer.Plan(cache, intent, text => text.ToUpperInvariant());

        var forms = plan.Counts["lexemeForms"].Filled + plan.Counts["allomorphs"].Filled;
        Assert.Equal(expected, forms);
        Assert.Equal(plan.Operations.Count, plan.Counts.Values.Sum(counts => counts.Filled));
        Assert.NotEmpty(plan.Examples);

        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        var run = ScratchDryRun.Of(cache, proposal);
        ProposalApplier.Apply(cache, proposal, run.Anchor, "motif-tests", "", ApplyModes.Person);

        var again = TransduceFormsComposer.Plan(cache, intent, text => text.ToUpperInvariant());
        Assert.Empty(again.Operations);
        Assert.Equal(plan.Counts["lexemeForms"].Filled, again.Counts["lexemeForms"].Skipped);
    }

    [Fact]
    public void AFilledTargetIsOnlyReplacedWhenOverwriteIsGiven()
    {
        var (cache, from) = ProjectWithTarget();
        var first = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text + "1");
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, first.Operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests", "", ApplyModes.Person);

        var kept = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text + "2");
        var replaced = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", true), text => text + "2");

        Assert.Empty(kept.Operations);
        Assert.Equal(first.Operations.Count, replaced.Operations.Count);
    }

    [Fact]
    public void AConverterThatReturnsNothingCountsEachFormAsFailed()
    {
        var (cache, from) = ProjectWithTarget();
        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), _ => string.Empty);
        Assert.Empty(plan.Operations);
        Assert.True(plan.Counts.Values.Sum(counts => counts.Failed) > 0);
    }

    [Fact]
    public void ATargetThatIsNotAVernacularWritingSystemIsRefusedWithTheRemedy()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var from = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var failure = Assert.Throws<TransduceWritingSystemException>(() =>
            TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text));
        Assert.Contains("compose-add-vernacular-writing-system", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownConverterIdIsRefused() =>
        Assert.Throws<UnknownConverterException>(() => ScriptConverter.Open("No-Such-Script"));

    [Fact]
    public void WordformsPhonemeCodesAndAllomorphsAreAllFilledAndStored()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("tamil", null), ("kadal", null)], "ka", allomorph: "kal");
        var to = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());

        Assert.True(plan.Counts["wordforms"].Filled >= 2);
        Assert.Equal(1, plan.Counts["phonemeCodes"].Filled);
        Assert.True(plan.Counts["allomorphs"].Filled >= 1, "an alternate form is an allomorph, not a lexeme form");
        Assert.True(plan.Examples.Count(example => example.Kind == "wordforms") <= TransduceFormsComposer.ExamplesPerKind);
        Assert.All(plan.Operations, operation => Assert.Null(operation.Rationale));
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests", "", ApplyModes.Person);

        Assert.Equal("TAMIL", seeded.Wordforms[0].Form.get_String(to).Text);
        Assert.Equal("KADAL", seeded.Wordforms[1].Form.get_String(to).Text);
        Assert.Equal("KA", seeded.Code.Representation.get_String(to).Text);
        Assert.Equal("KAL", seeded.Allomorph!.Form.get_String(to).Text);
    }

    [Fact]
    public void AWordformWhoseResultAnotherWordformHoldsIsFailedAndNotStaged()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("ab", null), ("zz", "AB")], null);

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());

        var example = Assert.Single(plan.Examples, item => item.Outcome == "duplicate");
        Assert.Equal(("wordforms", "ab", "AB"), (example.Kind, example.Source, example.Result));
        Assert.Equal(1, plan.Counts["wordforms"].Failed);
        Assert.DoesNotContain(plan.Operations, operation => operation.Target == CanonicalId.FromGuid(seeded.Wordforms[0].Guid));
    }

    [Fact]
    public void TwoWordformsThatConvertToTheSameTextStageOnlyTheFirst()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("ab", null), ("AB", null)], null);

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());

        var staged = plan.Operations.Count(operation => seeded.Wordforms.Any(word => operation.Target == CanonicalId.FromGuid(word.Guid)));
        Assert.Equal(1, staged);
        Assert.Equal(1, plan.Counts["wordforms"].Failed);
        Assert.Contains(plan.Examples, item => item.Outcome == "duplicate");
    }

    [Fact]
    public void ApplyRefusesAWordformWhoseTextAnotherWordformTookAfterThePlan()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("ab", null)], null);
        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());
        Seed(cache, from, [("other", "AB")], null);

        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        var failure = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, proposal));

        Assert.Contains("already exists", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal("", seeded.Wordforms[0].Form.get_String(cache.WritingSystemFactory.GetWsFromStr("ta-Latn")).Text ?? "");
    }

    [Fact]
    public void AFormAlreadyEqualToTheResultInNfdIsSkippedEvenWithOverwrite()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("a", "\u0101")], null);

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "fixed", true), _ => "\u0101");

        Assert.DoesNotContain(plan.Operations, operation => operation.Target == CanonicalId.FromGuid(seeded.Wordforms[0].Guid));
        Assert.True(plan.Counts["wordforms"].Skipped >= 1);
    }

    [Fact]
    public void ForTheCommandWriteStagesOneDraftThatAnApplyFills()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("tamil", null), .. Enumerable.Range(0, 200).Select(index => ($"{TamilLike[index % TamilLike.Length]}{index}", (string?)null))], null);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new(path, version, "transduce", "Fill ta-Latn"), TestActors.Person).Succeeded);

        var dry = FormsTransduceCommand.Run(new(path, from, "ta-latn", "Any-Upper"), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.False(dry.Value!.Written);
        Assert.Equal("ta-Latn", dry.Value.To);

        var written = FormsTransduceCommand.Run(new(path, from, "ta-Latn", "Any-Upper", Write: true, Draft: "transduce"), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(dry.Value.Filled, written.Value!.Filled);
        Assert.True(written.Value.Examples.Count <= 4 * 2 * TransduceFormsComposer.ExamplesPerKind);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, version, "transduce"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        Proposal stored;
        string json;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var (record, envelope) = new ProposalRepository(database).GetFinalized(CanonicalId.Parse(finalized.Value!.ProposalId));
            stored = envelope;
            json = record.ProposalJson!;
        }
        // One write is its id, kind, target and text only; 90,000 wordforms must stay in the low tens of megabytes.
        var bytesPerOperation = Encoding.UTF8.GetByteCount(json) / stored.Operations.Count;
        Assert.True(bytesPerOperation < 350, $"{bytesPerOperation} bytes per operation");
        Assert.Equal(written.Value.Filled, stored.Operations.Count);
        Assert.All(stored.Operations, operation => Assert.Null(operation.Rationale));
        ProposalApplier.Apply(cache, stored, ScratchDryRun.Of(cache, stored).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal("TAMIL", seeded.Wordforms[0].Form.get_String(cache.WritingSystemFactory.GetWsFromStr("ta-Latn")).Text);
    }

    [Fact]
    public void KindsLimitWhatIsConvertedAndTheOthersAreNotRead()
    {
        var (cache, from) = ProjectWithTarget();
        Seed(cache, from, [("tamil", null)], "ka", allomorph: "kal");

        var codesOnly = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false, null, TransduceFormsIntent.ParseKinds("phoneme-code")),
            text => text.ToUpperInvariant());
        Assert.Equal(1, codesOnly.Counts["phonemeCodes"].Filled);
        Assert.Equal(0, codesOnly.Counts["wordforms"].Filled + codesOnly.Counts["lexemeForms"].Filled + codesOnly.Counts["allomorphs"].Filled);
        Assert.Single(codesOnly.Operations);

        var allButCodes = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false, null, TransduceFormsIntent.ParseKinds("lexeme, allomorph,wordform")),
            text => text.ToUpperInvariant());
        Assert.Equal(0, allButCodes.Counts["phonemeCodes"].Filled);
        Assert.True(allButCodes.Counts["wordforms"].Filled >= 1);
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => TransduceFormsIntent.ParseKinds("lexeme,sentence"));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => TransduceFormsIntent.ParseKinds("lexeme,lexeme"));
    }

    [Fact]
    public void ARulesFileConvertsDeterministicallyAndTheDraftRecordsItsHashAndKinds()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("tamil", null)], "ka");
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var rulesText = "a → A ;\nk → K ;\n";
        var rulesFile = Path.Combine(Path.GetDirectoryName(path)!, "upper.rules");
        File.WriteAllText(rulesFile, rulesText);
        var hash = SIL.Motif.Runner.Composers.TransduceFormsIntent.RulesSha256(rulesText);
        Assert.True(ProposalCommands.New(new(path, version, "rules", "Fill ta-Latn"), TestActors.Person).Succeeded);

        var dry = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: rulesFile, Kinds: "phoneme-code"), TestActors.Person);
        var again = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: rulesFile, Kinds: "phoneme-code"), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.Equal(hash, dry.Value!.RulesSha256);
        Assert.Equal(dry.Value.Examples, again.Value!.Examples);
        Assert.Equal(1, dry.Value.Filled);
        Assert.Contains(dry.Value.Examples, example => example is { Kind: "phonemeCodes", Source: "ka", Result: "KA" });

        var written = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, Write: true, Draft: "rules", ConverterRules: rulesFile, Kinds: "phoneme-code"), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        var rationale = ProposalCommands.Show(new(path, version, "rules"), TestActors.Person).Value!.Rationale!.Markdown;
        Assert.Contains(hash, rationale, StringComparison.Ordinal);
        Assert.Contains("phonemeCodes", rationale, StringComparison.Ordinal);
        Assert.NotNull(seeded.Code);
    }

    [Fact]
    public void BadRulesAndBadRequestsAreRefusedBeforeAnyDraftIsTouched()
    {
        var (cache, from) = ProjectWithTarget();
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var bad = Path.Combine(Path.GetDirectoryName(path)!, "bad.rules");
        File.WriteAllText(bad, "a → b ;\nc → [d ;\n");

        var refused = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: bad), TestActors.Person);
        Assert.Equal("forms-transduce.rules-invalid", refused.Refusal!.Code);
        Assert.Contains("offset", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("forms-transduce.rules-invalid",
            FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: bad + ".missing"), TestActors.Person).Refusal!.Code);
        Assert.Equal("forms-transduce.request-invalid",
            FormsTransduceCommand.Run(new(path, from, "ta-Latn", "Any-Upper", ConverterRules: bad), TestActors.Person).Refusal!.Code);
        Assert.Equal("forms-transduce.request-invalid",
            FormsTransduceCommand.Run(new(path, from, "ta-Latn", "Any-Upper", Kinds: "sentence"), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void ARulesDraftReplaysFromItsStoredRulesAfterTheFileIsGone()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("tamil", null)], "ka");
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var rulesFile = Path.Combine(Path.GetDirectoryName(path)!, "replay.rules");
        File.WriteAllText(rulesFile, "a → A ;\nk → K ;\n");
        Assert.True(ProposalCommands.New(new(path, version, "replay", "Fill ta-Latn"), TestActors.Person).Succeeded);
        var written = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, Write: true, Draft: "replay", ConverterRules: rulesFile, Kinds: "phoneme-code"), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        File.Delete(rulesFile);

        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, version, "replay"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Proposal stored;
        using (var database = ProjectMotifDatabase.Open(path))
            stored = new ProposalRepository(database).GetFinalized(CanonicalId.Parse(finalized.Value!.ProposalId)).Item2;
        ProposalApplier.Apply(cache, stored, ScratchDryRun.Of(cache, stored).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal("KA", seeded.Code.Representation.get_String(cache.WritingSystemFactory.GetWsFromStr("ta-Latn")).Text);
    }

    [Fact]
    public void RulesFilesThatAreTooBigNotUtf8OrNotAFileAreRefusedWithTheReason()
    {
        var (cache, from) = ProjectWithTarget();
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var directory = Path.GetDirectoryName(path)!;
        var big = Path.Combine(directory, "big.rules");
        File.WriteAllText(big, new string('#', FormsTransduceCommand.MaxRulesBytes + 1));
        var bigRefusal = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: big), TestActors.Person).Refusal!;
        Assert.Equal("forms-transduce.rules-invalid", bigRefusal.Code);
        Assert.Contains((FormsTransduceCommand.MaxRulesBytes + 1).ToString(), bigRefusal.Message, StringComparison.Ordinal);
        Assert.Contains(FormsTransduceCommand.MaxRulesBytes.ToString(), bigRefusal.Message, StringComparison.Ordinal);

        var latin1 = Path.Combine(directory, "latin1.rules");
        File.WriteAllBytes(latin1, [(byte)'a', (byte)' ', 0xE9]);
        var utf8Refusal = FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: latin1), TestActors.Person).Refusal!;
        Assert.Equal("forms-transduce.rules-invalid", utf8Refusal.Code);
        Assert.Contains("UTF-8", utf8Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("offset 2", utf8Refusal.Message, StringComparison.Ordinal);

        Assert.Equal("forms-transduce.rules-invalid",
            FormsTransduceCommand.Run(new(path, from, "ta-Latn", null, ConverterRules: directory), TestActors.Person).Refusal!.Code);
        Assert.Equal("forms-transduce.request-invalid",
            FormsTransduceCommand.Run(new(path, from, "ta-Latn", null), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void AStoredRulesIntentIsRefusedWhenItsHashDoesNotMatchTheRules()
    {
        var json = System.Text.Json.JsonDocument.Parse(
            """{"from":"ta","to":"ta-Latn","rules":"a → b ;","rulesSha256":"00"}""").RootElement;
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => TransduceFormsIntentParser.Parse(json));
        var both = System.Text.Json.JsonDocument.Parse(
            """{"from":"ta","to":"ta-Latn","rules":"a → b ;","converter":"Any-Upper"}""").RootElement;
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => TransduceFormsIntentParser.Parse(both));
    }

    private static readonly string[] TamilLike = ["kaṭaiyai", "koṇṭu", "maṉitaṉ", "tamiḻ"];

    [Fact]
    public void ComposingTheTransduceVerbAloneSetsTheDraftRationaleOnceAndNeverOverAnAuthors()
    {
        var (cache, from) = ProjectWithTarget();
        Seed(cache, from, [("tamil", null)], null);
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var intent = $$"""{"from":"{{from}}","to":"ta-Latn","converter":"Any-Upper"}""";
        foreach (var draft in new[] { "bare", "authored" })
            Assert.True(ProposalCommands.New(new(path, version, draft, "Fill ta-Latn"), TestActors.Person).Succeeded);
        var proposal = ProposalCommands.Show(new(path, version, "authored"), TestActors.Person).Value!.ProposalId;
        Assert.True(ProposalTexts.SetRationale(new(path, version, proposal, "My own words.")).Succeeded);

        Assert.True(ProposalCommands.ComposeIntent(new(path, version, "bare", "compose-transduce-forms", intent), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.ComposeIntent(new(path, version, "authored", "compose-transduce-forms", intent), TestActors.Person).Succeeded);

        Assert.Contains("Any-Upper", ProposalCommands.Show(new(path, version, "bare"), TestActors.Person).Value!.Rationale!.Markdown, StringComparison.Ordinal);
        Assert.Equal("My own words.", ProposalCommands.Show(new(path, version, "authored"), TestActors.Person).Value!.Rationale!.Markdown);
    }

    [Fact]
    public void AWordformWriteNamesItsWritingSystemInCanonicalForm()
    {
        var (cache, _) = ProjectWithTarget();
        var word = Seed(cache, "ta-Latn", [("x", null)], null).Wordforms[0];
        var write = new OperationEnvelope(CanonicalId.Mint(), SIL.Motif.Runner.Operations.WfiWordformFormOperationKinds.SetForm,
            target: CanonicalId.FromGuid(word.Guid), after: System.Text.Json.JsonSerializer.SerializeToElement(new { ws = "ta-latn", text = "y" }));
        Assert.Equal(("ta-Latn", "y"), SIL.Motif.Runner.Operations.WfiWordformFormSetPayload.Parse(write.After!.Value));
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, [write]);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal("y", word.Form.get_String(cache.WritingSystemFactory.GetWsFromStr("ta-Latn")).Text);
    }

    private sealed record Seeded(IWfiWordform[] Wordforms, IPhCode Code, IMoStemAllomorph? Allomorph);

    // Adds wordforms (source, optional target), one phoneme with a code, and optionally an alternate form.
    private static Seeded Seed(LcmCache cache, string from, (string Source, string? Target)[] words, string? code, string? allomorph = null)
    {
        var fromWs = cache.WritingSystemFactory.GetWsFromStr(from);
        var toWs = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        var services = cache.ServiceLocator;
        var created = new List<IWfiWordform>();
        IPhCode? phCode = null;
        IMoStemAllomorph? alternate = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var (source, target) in words)
            {
                var word = services.GetInstance<IWfiWordformFactory>().Create();
                word.Form.set_String(fromWs, TsStringUtils.MakeString(source, fromWs));
                if (target is not null) word.Form.set_String(toWs, TsStringUtils.MakeString(target.Normalize(NormalizationForm.FormD), toWs));
                created.Add(word);
            }
            if (code is not null)
            {
                var sets = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS;
                if (sets.Count == 0) sets.Add(services.GetInstance<IPhPhonemeSetFactory>().Create());
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                sets[0].PhonemesOC.Add(phoneme);
                phCode = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(phCode);
                phCode.Representation.set_String(fromWs, TsStringUtils.MakeString(code, fromWs));
            }
            if (allomorph is not null)
            {
                var entry = services.GetInstance<ILexEntryRepository>().AllInstances().First();
                alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alternate);
                alternate.Form.set_String(fromWs, TsStringUtils.MakeString(allomorph, fromWs));
            }
        });
        return new Seeded([.. created], phCode!, alternate);
    }

    private (LcmCache Cache, string From) ProjectWithTarget()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var from = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var add = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", null)));
        ProposalApplier.Apply(cache, add, ScratchDryRun.Of(cache, add).Anchor, "motif-tests", "", ApplyModes.Person);
        return (cache, from);
    }
}
