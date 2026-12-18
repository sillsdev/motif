using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--at draft:</c> over a recorded corpus parse: exact kinds, placement, refused operations and the whole corpus.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class StructuralWhatIfTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("structural-what-if").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string G(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:x12}").ToString("D");

    private static readonly string Root = G(0xa1), Sm = G(0xb1), Om = G(0xb2), Fused = G(0xa2);
    private static readonly string Slot = G(0x51), Class = G(0x61), Template = G(0x71);
    private static readonly string[] Entries = Enumerable.Range(1, 4).Select(n => G(0xe0 + n)).ToArray();

    private static string Form(string msa) => msa.Replace("a", "c").Replace("b", "d");

    private static string Line(string word, params (string Msa, string Text)[][] readings) => LineWith(word, false, readings);

    private static string LineWith(string word, bool capped, params (string Msa, string Text)[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            var spans = new JsonArray();
            var at = 0;
            for (var item = 0; item < reading.Length; item++)
            {
                morphs.Add(new JsonObject { ["form"] = Form(reading[item].Msa), ["msa"] = reading[item].Msa, ["inflType"] = null, ["guessedString"] = null });
                var end = at + reading[item].Text.Length;
                spans.Add(new JsonObject
                {
                    ["item"] = item, ["reason"] = null, ["rule"] = null,
                    ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(at, end), ["segments"] = new JsonArray(at, end), ["text"] = reading[item].Text }),
                });
                at = end;
            }
            analyses.Add(new JsonObject
            {
                ["morphs"] = morphs,
                ["morphSpans"] = new JsonObject { ["morphemes"] = spans, ["segmentCount"] = at + 1, ["surface"] = word, ["unattributed"] = new JsonArray() },
            });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0,
            ["capped"] = capped, ["timedOut"] = false, ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private sealed class Recorded(string recording) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "structural-recorded".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-structural").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    private const int Fillers = 150;

    // The words differ in which markers they can take; w1 to w150 take the subject marker only.
    private static string Recording(bool extra = false) => string.Join("\n",(extra ? new[] { LineWith("capw", true, [(Root, "c"), (Sm, "apw")]) } : []).Concat(
        new[]
        {
            Line("alpha", [(Root, "al"), (Sm, "pha")]),
            Line("beta", [(Root, "be"), (Sm, "ta")], [(Root, "be"), (Om, "ta")]),
            Line("gamma", [(Root, "ga"), (Om, "mma")]),
            Line("delta", [(Fused, "delta")]),
            Line("tuku", [(Root, "tu"), (Fused, "ku")]),
        }.Concat(Enumerable.Range(1, Fillers).Select(n => Line("w" + n, [(Root, "w"), (Sm, n.ToString())]))))) + "\n";

    private string Corpus(bool extra = false)
    {
        var path = Path.Combine(_folder, "words.tsv");
        var words = new[] { "alpha", "beta", "gamma", "delta", "tuku" }.Concat(extra ? ["capw", "nowhere"] : []).Concat(Enumerable.Range(1, Fillers).Select(n => "w" + n));
        File.WriteAllText(path, string.Concat(words.Select((word, at) => word + "\t" + (1000 - at) + "\n")));
        return path;
    }

    private static MorphCatalog Catalog() => MorphCatalog.From(new (string, string, string)[]
    {
        (Root, Entries[0], MorphKinds.Stem), (Fused, Entries[1], MorphKinds.Stem), (Sm, Entries[2], MorphKinds.Inflectional), (Om, Entries[3], MorphKinds.Inflectional),
    });

    private static StructureMap Structure() => StructureMap.From(
    [
        (Slot, StructureMap.Slot, [Om], []),
        (Template, StructureMap.Template, [Om], []),
        (Class, StructureMap.InflectionClass, [Sm], [Form(Sm)]),
    ]);

    private static DraftStep Step(string id, string kind, string? target = null, params (string Name, string[] Ids)[] ids) =>
        new(id, kind, target, ids.ToDictionary(item => item.Name, item => (IReadOnlyList<string>)item.Ids));

    private CommandOutcome<CorpusFormsResponse> Run(DraftStep[] steps, int? limit = null, string? outPath = null, bool force = false, string? where = null, bool extra = false)
    {
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "grammar");
        return CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(extra), where, GrammarPath: grammar, Limit: limit, WhatIfDraft: "my-draft", Out: outPath, Force: force),
            TestActors.Person, null, default, new Recorded(Recording(extra)), Path.Combine(_folder, "cache"), catalog: Catalog(), structural: new StructuralInputs(steps, Structure()));
    }

    [Fact]
    public void RetiringAnAllomorphLosesTheWordsWhoseOnlyRouteItIsAndReducesTheOthers()
    {
        var outcome = Run([Step("op1", "lexical/lexEntry/removeAlternateForm", Entries[2], ("form", [Form(Sm)]))], limit: 500);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var report = outcome.Value!.WhatIfDraft!;
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Exact, "form"), (row.Precision, row.ObjectKind));
        var lost = Fillers + 1;
        Assert.Equal(lost, report.Lost.Types);
        Assert.Equal(1, report.Reduced.Types);
        Assert.Equal(lost, row.Lost.Types);
        Assert.Equal(0, report.Candidates.Types);
        Assert.Equal(StructuralPrecision.Lost, report.Words.First(word => word.Word == "alpha").Outcome);
        Assert.Equal(StructuralPrecision.Reduced, report.Words.First(word => word.Word == "beta").Outcome);
        Assert.DoesNotContain(report.Words, word => word.Word is "gamma" or "delta");
    }

    [Fact]
    public void ACappedOrUnansweredWordIsListedUnderItsOwnOutcomeAndNeverCalledLost()
    {
        var outPath = Path.Combine(_folder, "affected.tsv");
        var outcome = Run([Step("op1", "lexical/lexEntry/removeAlternateForm", Entries[2], ("form", [Form(Sm)]))], limit: 500, outPath: outPath, extra: true);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var report = outcome.Value!.WhatIfDraft!;
        Assert.Equal(StructuralPrecision.CappedWord, report.Words.Single(word => word.Word == "capw").Outcome);
        Assert.Equal(StructuralPrecision.FailedWord, report.Words.Single(word => word.Word == "nowhere").Outcome);
        Assert.Equal(1, report.Capped.Types);
        Assert.Equal(1, report.Failed.Types);
        Assert.Equal(Fillers + 1, report.Lost.Types);
        var lines = File.ReadAllLines(outPath);
        Assert.Contains(lines, line => line.StartsWith("capped\tcapw\t", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("failed\tnowhere\t", StringComparison.Ordinal));
    }

    [Fact]
    public void ADeletedAllomorphWithDuplicateSurvivorsIsACandidateNeverLost()
    {
        var outcome = Run([Step("op1", "lexical/lexEntry/deleteAlternateForm", Entries[2], ("forms", [Form(Sm)]), ("duplicateSurvivors", [Form(Om)]))], limit: 500);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var report = outcome.Value!.WhatIfDraft!;
        Assert.Equal(StructuralPrecision.Candidate, Assert.Single(report.Operations).Precision);
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(0, report.Reduced.Types);
        Assert.Equal(Fillers + 2, report.Candidates.Types);
    }

    [Fact]
    public void AnUnreadableProjectFileRefusesWithTheDraftUnreadableCode()
    {
        var bad = Path.Combine(_folder, "bad.fwdata");
        File.WriteAllText(bad, "this is not xml");
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "grammar");
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(Corpus(), null, GrammarPath: grammar, ProjectPath: bad, WhatIfDraft: "my-draft"),
            TestActors.Person, null, default, new Recorded(Recording()), Path.Combine(_folder, "cache"), catalog: Catalog(),
            structural: new StructuralInputs([Step("op1", "lexical/lexEntry/remove", Entries[0])], null));
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryDraftUnreadable, outcome.Refusal!.Code);
    }

    [Fact]
    public void ARemovedSlotMayLoseTheWordsWhoseEveryReadingUsesAnAnalysisInItAndNeverCallsThemLost()
    {
        var report = Run([Step("op1", "grammar/partOfSpeech/deleteAffixSlots", Slot)]).Value!.WhatIfDraft!;
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Placement, StructureMap.Slot), (row.Precision, row.ObjectKind));
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(["gamma"], report.Words.Where(word => word.Outcome == StructuralPrecision.MayLose).Select(word => word.Word));
        Assert.Equal(["beta"], report.Words.Where(word => word.Outcome == StructuralPrecision.CandidateWord).Select(word => word.Word));
    }

    // Placement fixture: two stem classes under one parent.
    private static readonly string StemA = G(0xa3), StemB = G(0xa4), StemV = G(0xa5), AffP = G(0xa6), AffN = G(0xa7), AffV = G(0xa8), Deriv = G(0xa9), StemN = G(0xaa), AffC = G(0xad);
    private static readonly string ClassP = G(0x62), ClassQ = G(0x63), ClassC1 = G(0x64), ClassC2 = G(0x65), Noun = G(0x81), Verb = G(0x82), Slot1 = G(0x91), Slot2 = G(0x92), SiblingForm = G(0x9f), CircumfixEntry = G(0xe9);

    private static MorphCatalog PlacementCatalog() => MorphCatalog.From(new (string, string, string)[]
    {
        (StemA, Entries[0], MorphKinds.Stem), (StemB, Entries[1], MorphKinds.Stem), (StemV, Entries[2], MorphKinds.Stem),
        (AffP, Entries[3], MorphKinds.Inflectional), (AffN, G(0xe5), MorphKinds.Inflectional), (AffV, G(0xe6), MorphKinds.Inflectional), (Deriv, G(0xe7), MorphKinds.Derivational),
        (StemN, G(0xe8), MorphKinds.Stem), (AffC, G(0xec), MorphKinds.Inflectional),
    });

    private static StructureMap PlacementStructure()
    {
        var map = StructureMap.From(
        [
            (ClassP, StructureMap.InflectionClass, [], []), (ClassQ, StructureMap.InflectionClass, [], []),
            (ClassC1, StructureMap.InflectionClass, [], []), (ClassC2, StructureMap.InflectionClass, [], []),
            (Slot1, StructureMap.Slot, [AffN], []), (Slot2, StructureMap.Slot, [AffV], []),
        ]);
        map.SetClassParent(ClassC1, ClassP);
        map.SetClassParent(ClassC2, ClassP);
        map.SetStemClass(StemA, ClassC1);
        map.SetStemClass(StemB, ClassC2);
        map.AddFormClass(Form(AffP), ClassP);
        map.DeclarePos(Noun);
        map.DeclarePos(Verb);
        foreach (var (msa, pos) in new[] { (StemA, Noun), (StemB, Noun), (StemV, Verb), (AffP, Noun), (AffN, Noun), (AffV, Verb) }) map.SetPos(msa, pos);
        map.SetPos(StemN, Noun);
        map.SetPos(AffC, Noun);
        map.SetDefaultClass(Noun, ClassC1);
        map.AddFormOwner(Form(AffC), CircumfixEntry);
        map.AddFormOwner(SiblingForm, CircumfixEntry);
        map.AddFormClass(SiblingForm, ClassP);
        map.AddClassRef(Deriv, ClassP);
        map.AddMsaSlot(AffN, Slot1);
        map.AddMsaSlot(AffV, Slot2);
        return map;
    }

    private static readonly string[] PlacementWords = ["only", "alt", "bee", "plain", "chain", "verb", "dflt", "circ", "dchain", "bare", "sdb"];

    private static string PlacementRecording() => string.Join("\n",
    [
        Line("only", [(StemA, "o"), (AffP, "nly")]),
        Line("alt", [(StemA, "a"), (AffP, "lt")], [(StemA, "a"), (AffN, "lt")]),
        Line("bee", [(StemB, "b"), (AffP, "ee")]),
        Line("plain", [(StemA, "pl"), (AffN, "ain")]),
        Line("chain", [(StemA, "c"), (Deriv, "ha"), (AffN, "in")]),
        Line("verb", [(StemV, "ve"), (AffV, "rb")]),
        Line("dflt", [(StemN, "d"), (AffP, "flt")]),
        Line("circ", [(StemA, "c"), (AffC, "irc")]),
        Line("dchain", [(StemB, "d"), (Deriv, "c"), (AffP, "hain")]),
        Line("bare", [(StemA, "bare")]),
        Line("sdb", [(StemB, "s"), (Deriv, "db")]),
    ]) + "\n";

    private StructuralWhatIfReport Place(params DraftStep[] steps) => Place(steps, PlacementStructure());

    private StructuralWhatIfReport Place(DraftStep[] steps, StructureMap? structure, bool compound = false, string? recording = null)
    {
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "grammar");
        var corpus = Path.Combine(_folder, "placement.tsv");
        File.WriteAllText(corpus, string.Concat(PlacementWords.Concat(compound ? ["tuka"] : []).Select((word, at) => word + "\t" + (100 - at) + "\n")));
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, null, GrammarPath: grammar, WhatIfDraft: "my-draft"),
            TestActors.Person, null, default, new Recorded(recording ?? (compound ? PlacementRecording() + Line("tuka", [(StemA, "tu"), (StemB, "ka")]) + "\n" : PlacementRecording())), Path.Combine(_folder, "cache"), catalog: PlacementCatalog(), structural: new StructuralInputs(steps, structure));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.WhatIfDraft!;
    }

    private static string[] Words(StructuralWhatIfReport report, string outcome) => [.. report.Words.Where(word => word.Outcome == outcome).Select(word => word.Word).Order(StringComparer.Ordinal)];

    [Fact]
    public void AClassReparentListsEveryWordWhoseReadingRefersToTheClassItsAncestorsOrItsSubclassesAndNeverCallsThemLost()
    {
        var report = Place(Step("op1", "grammar/moInflClass/moveToOwner", ClassC1, ("fromOwner", [ClassP]), ("toOwner", [ClassQ])));
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Placement, StructureMap.InflectionClass), (row.Precision, row.ObjectKind));
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(["alt", "bare", "bee", "chain", "circ", "dchain", "dflt", "only", "plain", "sdb"], Words(report, StructuralPrecision.MayLose));
        Assert.DoesNotContain(report.Words, word => word.Word == "verb");
        Assert.Contains("may-lose words need a Trial parse", report.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void AStemWithNoClassTakesItsCategorysDefaultClassSoMovingThatClassListsItsWords()
    {
        var reparent = Place(Step("op1", "grammar/moInflClass/moveToOwner", ClassC1, ("fromOwner", [ClassP]), ("toOwner", [ClassQ])));
        Assert.Contains("dflt", Words(reparent, StructuralPrecision.MayLose));
        var retarget = Place(Step("op1", "grammar/moStemMsa/setInflectionClass", StemN, ("ref", [ClassQ])));
        Assert.Equal(["dflt"], Words(retarget, StructuralPrecision.MayLose));
        Assert.Equal(0, retarget.Lost.Types);
    }

    [Fact]
    public void AClassTheDerivationProducesIsNotAssumedUnaffectedAndACircumfixTakesItsClassesFromAnyPart()
    {
        var report = Place(Step("op1", "grammar/moInflClass/moveToOwner", ClassC1, ("fromOwner", [ClassP]), ("toOwner", [ClassQ])));
        Assert.Contains("dchain", Words(report, StructuralPrecision.MayLose));
        Assert.Contains("circ", Words(report, StructuralPrecision.MayLose));
        Assert.Contains("sdb", Words(report, StructuralPrecision.MayLose));
    }

    [Fact]
    public void ARetargetedCategoryNeverLosesAWordAndListsBareStemsAndEveryWordOfTheCategories()
    {
        var report = Place(Step("op1", "grammar/moInflAffMsa/setPartOfSpeech", AffN, ("ref", [Verb])));
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Placement, "msa"), (row.Precision, row.ObjectKind));
        Assert.Equal(0, report.Lost.Types);
        Assert.Contains("plain", Words(report, StructuralPrecision.MayLose));
        Assert.Contains("chain", Words(report, StructuralPrecision.MayLose));
        var bare = Place(Step("op1", "grammar/moStemMsa/setPartOfSpeech", StemA, ("ref", [Verb])));
        Assert.Contains("bare", Words(bare, StructuralPrecision.MayLose));
        Assert.Equal(0, bare.Lost.Types);
    }

    [Fact]
    public void ARetargetOfAStemAndItsAffixTogetherIsJudgedOnTheWholeDraftAndNeverLost()
    {
        var report = Place(
            Step("op1", "grammar/moStemMsa/setPartOfSpeech", StemA, ("ref", [Verb])),
            Step("op2", "grammar/moInflAffMsa/setPartOfSpeech", AffN, ("ref", [Verb])));
        Assert.Equal(0, report.Lost.Types);
        Assert.Contains("plain", Words(report, StructuralPrecision.MayLose));
    }

    [Fact]
    public void RemovingASlotNeverLosesAWordAndMovingAnAffixBetweenSlotsOnlyMayLoseIt()
    {
        var sole = Place(Step("op1", "grammar/moInflAffMsa/removeRefSlots", AffN, ("member", [Slot1])));
        Assert.Equal(0, sole.Lost.Types);
        Assert.Equal(["chain", "plain"], Words(sole, StructuralPrecision.MayLose));
        var move = Place(Step("op1", "grammar/moInflAffMsa/removeRefSlots", AffN, ("member", [Slot1])), Step("op2", "grammar/moInflAffMsa/addRefSlots", AffN, ("member", [Slot2])));
        Assert.Equal(0, move.Lost.Types);
        Assert.Equal(["chain", "plain"], Words(move, StructuralPrecision.MayLose));
    }

    [Fact]
    public void AReparentIsRefusedWhenAPhonologicalRuleNamesAMovedClassAndTheRefusalNamesTheRule()
    {
        var structure = PlacementStructure();
        var rule = G(0x777);
        structure.AddRuleFeat(ClassC1, rule);
        var report = Place([Step("op1", "grammar/moInflClass/moveToOwner", ClassC1, ("fromOwner", [ClassP]), ("toOwner", [ClassQ]))], structure);
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (row.Precision, row.Refusal));
        Assert.Contains(rule, row.Note, StringComparison.Ordinal);
        Assert.Empty(report.Words);
    }

    [Fact]
    public void ARuleRequiringAnAncestorOfTheMovedClassRefusesTheReparentEvenForABareStem()
    {
        var structure = PlacementStructure();
        structure.AddRuleFeat(ClassP, G(0x778));
        var report = Place([Step("op1", "grammar/moInflClass/moveToOwner", ClassC1, ("fromOwner", [ClassP]), ("toOwner", [ClassQ]))], structure);
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (report.Operations[0].Precision, report.Operations[0].Refusal));
    }

    [Fact]
    public void DefaultClassAndRuleFeatureEditsAreRefused()
    {
        var report = Place(
            Step("op1", "grammar/partOfSpeech/setDefaultInflectionClass", Noun, ("ref", [ClassQ])),
            Step("op2", "grammar/phSegRuleRHS/addRefReqRuleFeats", G(0x779), ("member", [G(0x778)])),
            Step("op3", "grammar/phPhonRuleFeat/setItem", G(0x778), ("ref", [ClassQ])));
        Assert.All(report.Operations, row => Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (row.Precision, row.Refusal)));
        Assert.Equal(3, report.Refused);
    }

    [Fact]
    public void AReparentUnderItsOwnSubclassIsRefusedNotLooped()
    {
        var report = Place(Step("op1", "grammar/moInflClass/moveToOwner", ClassP, ("fromOwner", [Noun]), ("toOwner", [ClassC1])));
        Assert.Equal(StructuralPrecision.Refused, Assert.Single(report.Operations).Precision);
    }

    [Theory]
    [InlineData("grammar/moDerivAffMsa/setToPartOfSpeech")]
    [InlineData("grammar/moDerivAffMsa/clearToPartOfSpeech")]
    [InlineData("grammar/moDerivAffMsa/setFromPartOfSpeech")]
    [InlineData("grammar/moDerivAffMsa/clearFromPartOfSpeech")]
    public void ADerivationalCategoryRetargetListsTheWordsWhoseReadingsUseTheAffixAndNeverCallsThemLost(string kind)
    {
        var report = Place(Step("op1", kind, Deriv, ("ref", [Verb])), Step("op2", "grammar/moInflAffMsa/setPartOfSpeech", AffN, ("ref", [Verb])));
        var row = report.Operations[0];
        Assert.Equal((StructuralPrecision.Placement, "msa", null), (row.Precision, row.ObjectKind, row.Refusal));
        Assert.Equal(0, report.Refused);
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(["chain", "dchain", "sdb"], Words(report, StructuralPrecision.MayLose).Intersect(["chain", "dchain", "sdb"]).Order(StringComparer.Ordinal));
        Assert.Equal(3, row.MayLose.Types);
        Assert.Contains("none that would gain one", row.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("grammar/moDerivAffMsa/setFromInflectionClass")]
    [InlineData("grammar/moDerivAffMsa/clearFromInflectionClass")]
    [InlineData("grammar/moDerivAffMsa/setToInflectionClass")]
    [InlineData("grammar/moDerivAffMsa/clearToInflectionClass")]
    public void ADerivationalClassRetargetListsTheWordsWhoseReadingsUseTheAffix(string kind)
    {
        var report = Place(Step("op1", kind, Deriv, ("ref", [ClassQ])));
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Placement, "msa", null), (row.Precision, row.ObjectKind, row.Refusal));
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(["chain", "dchain", "sdb"], Words(report, StructuralPrecision.MayLose));
        Assert.Empty(Words(report, StructuralPrecision.CandidateWord));
    }

    [Fact]
    public void ADerivationalClassRetargetIsRefusedWhenARuleNamesAClassItTouchesOrTheStructureCannotBeRead()
    {
        var map = PlacementStructure();
        map.AddRuleFeat(ClassP, G(0x777));
        var named = Place([Step("op1", "grammar/moDerivAffMsa/setToInflectionClass", Deriv, ("ref", [ClassQ]))], map).Operations[0];
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (named.Precision, named.Refusal));
        Assert.Contains(G(0x777), named.Note, StringComparison.Ordinal);
        Assert.Contains("grammar/moDerivAffMsa/setToInflectionClass", named.Note, StringComparison.Ordinal);
        var unread = Place([Step("op1", "grammar/moDerivAffMsa/setToInflectionClass", Deriv, ("ref", [ClassQ]))], null).Operations[0];
        Assert.Equal(StructuralPrecision.Refused, unread.Precision);
    }

    [Theory]
    [InlineData("grammar/moEndoCompound/setHeadLast")]
    [InlineData("grammar/moEndoCompound/clearHeadLast")]
    [InlineData("grammar/moCompoundRule/setDisabled")]
    [InlineData("grammar/moCompoundRule/clearDisabled")]
    [InlineData("grammar/moCompoundRule/addRefToProdRestrict")]
    [InlineData("grammar/moCompoundRule/removeRefToProdRestrict")]
    [InlineData("grammar/moExoCompound/setOverridingMsa")]
    [InlineData("grammar/moMorphData/setNoDefaultCompounding")]
    public void ACompoundRuleEditListsTheWordsWithAReadingOfTwoOrMoreStemsAndNeverCallsThemLost(string kind)
    {
        var report = Place([Step("op1", kind, G(0xc0))], PlacementStructure(), compound: true);
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Placement, "compound", null), (row.Precision, row.ObjectKind, row.Refusal));
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(["tuka"], Words(report, StructuralPrecision.MayLose));
        Assert.Empty(Words(report, StructuralPrecision.CandidateWord));
        Assert.Equal(0, report.Refused);
    }

    [Theory]
    [InlineData("grammar/moMorphData/createCompoundRule")]
    [InlineData("grammar/moCompoundRule/createSomething")]
    public void ANewCompoundRuleIsRefusedBecauseItOnlyAddsReadingsAndTheNoteNamesTheKindAndTheFallback(string kind)
    {
        var report = Place([Step("op1", kind, G(0xc0))], PlacementStructure(), compound: true);
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial, "compound"), (row.Precision, row.Refusal, row.ObjectKind));
        Assert.Contains($"'{kind}'", row.Note, StringComparison.Ordinal);
        Assert.Contains("motif finalize --project <fwdata> --draft <name>", row.Note, StringComparison.Ordinal);
        Assert.Contains("motif trial --project <fwdata> <proposalId> --wait", row.Note, StringComparison.Ordinal);
        Assert.Empty(report.Words);
    }

    [Fact]
    public void ADraftWhatIfListsExactlyTheWordsAFinalizedProposalsTrialParseChangesForTheSameDerivationalEdit()
    {
        // A recorded Trial parse: words that used the affix change, no other does.
        var baseline = PlacementRecording().TrimEnd('\n').Split('\n');
        var trial = baseline.Select(line => line.Contains(Deriv) ? line.Replace(Deriv, G(0xffe)) : line).ToArray();
        var changed = PlacementWords.Where((word, at) => baseline[at] != trial[at]).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["chain", "dchain", "sdb"], changed);
        var report = Place([Step("op1", "grammar/moDerivAffMsa/setToPartOfSpeech", Deriv, ("ref", [Verb]))], PlacementStructure());
        var listed = report.Words.Select(word => word.Word).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(changed, listed);
        Assert.Equal(0, report.Lost.Types);
        Assert.Equal(0, report.Refused);
    }

    [Fact]
    public void APlacementOperationIsRefusedWhenTheProjectStructureCannotBeRead()
    {
        var report = Place([Step("op1", "grammar/moInflClass/moveToOwner", ClassC1, ("toOwner", [ClassQ]))], null);
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (row.Precision, row.Refusal));
        Assert.Empty(report.Words);
    }

    [Fact]
    public void AnOperationTheCorpusParseDoesNotCostIsRefusedInItsRowAndTheOthersStillAnswer()
    {
        var report = Run(
        [
            Step("op1", "grammar/phPhonData/createPhonRules", G(0x999)),
            Step("op2", "lexical/lexEntry/removeAlternateForm", Entries[2], ("form", [Form(Sm)])),
        ], limit: 500).Value!.WhatIfDraft!;
        Assert.Equal(2, report.Operations.Count);
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (report.Operations[0].Precision, report.Operations[0].Refusal));
        Assert.Equal("op1", report.Operations[0].OperationId);
        Assert.Contains("grammar/phPhonData/createPhonRules", report.Operations[0].Note, StringComparison.Ordinal);
        Assert.Equal(1, report.Refused);
        Assert.Equal(Fillers + 1, report.Lost.Types);
    }

    [Fact]
    public void TheWholeCorpusIsUsedAndTheLimitOnlyCapsTheListedWords()
    {
        var path = Path.Combine(_folder, "affected.tsv");
        var report = Run([Step("op1", "lexical/lexEntry/removeAlternateForm", Entries[2], ("form", [Form(Sm)]))], limit: 5, outPath: path).Value!.WhatIfDraft!;
        Assert.Equal(Fillers + 1, report.Lost.Types);
        Assert.Equal(Fillers + 2, report.WordTypes);
        Assert.Equal(5, report.Words.Count);
        Assert.Equal(Fillers + 2, report.Written!.Words);
        var lines = File.ReadAllLines(path);
        Assert.Equal(Fillers + 2, lines.Length);
        Assert.Contains("lost\talpha\t1000\top1", lines);
        Assert.Contains("reduced\tbeta\t999\top1", lines);
        var again = Run([Step("op1", "lexical/lexEntry/removeAlternateForm", Entries[2], ("form", [Form(Sm)]))], outPath: path);
        Assert.False(again.Succeeded);
        Assert.True(Run([Step("op1", "lexical/lexEntry/removeAlternateForm", Entries[2], ("form", [Form(Sm)]))], outPath: path, force: true).Succeeded);
    }

    [Theory]
    [InlineData("lexical/lexEntry/clearOptional")]
    [InlineData("grammar/partOfSpeech/deleteInflectionClasses")]
    [InlineData("grammar/moInflAffMsa/addRefSlots")]
    public void EveryUncostedOperationKindIsRefusedByDefault(string kind)
    {
        var report = Run([Step("op1", kind, G(0x888))]).Value!.WhatIfDraft!;
        Assert.Equal((StructuralPrecision.Refused, RefusalCodes.QueryDraftOperationNeedsTrial), (report.Operations[0].Precision, report.Operations[0].Refusal));
        Assert.Empty(report.Words);
    }

    [Fact]
    public void TheStructureMapReadsSlotsTemplatesAndClassesFromTheProjectFileAndTheClassReachesItsSubclasses()
    {
        var parentClass = G(0x62);
        var path = Path.Combine(_folder, "project.fwdata");
        File.WriteAllText(path, $"""
            <languageproject version="{FwdataLexicon.SupportedVersion}">
            <rt class="MoInflAffixSlot" guid="{Slot}" />
            <rt class="MoInflAffixTemplate" guid="{Template}"><PrefixSlots><objsur guid="{Slot}" t="r" /></PrefixSlots></rt>
            <rt class="MoInflClass" guid="{parentClass}" ownerguid="{G(0x1)}" />
            <rt class="MoInflClass" guid="{Class}" ownerguid="{parentClass}" />
            <rt class="MoInflAffMsa" guid="{Sm}"><Slots><objsur guid="{Slot}" t="r" /></Slots></rt>
            <rt class="PartOfSpeech" guid="{Noun}" ownerguid="{G(0x2)}"><DefaultInflectionClass><objsur guid="{Class}" t="r" /></DefaultInflectionClass></rt>
            <rt class="PhPhonRuleFeat" guid="{G(0x778)}" ownerguid="{G(0x1)}"><Item><objsur guid="{Class}" t="r" /></Item></rt>
            <rt class="PhSegRuleRHS" guid="{G(0x779)}" ownerguid="{G(0x777)}"><ReqRuleFeats><objsur guid="{G(0x778)}" t="r" /></ReqRuleFeats></rt>
            <rt class="PartOfSpeech" guid="{Verb}" ownerguid="{Noun}" />
            <rt class="MoStemMsa" guid="{Root}"><PartOfSpeech><objsur guid="{Verb}" t="r" /></PartOfSpeech><InflectionClass><objsur guid="{Class}" t="r" /></InflectionClass></rt>
            <rt class="MoAffixAllomorph" guid="{Form(Sm)}"><InflectionClasses><objsur guid="{Class}" t="r" /></InflectionClasses></rt>
            </languageproject>
            """);
        var map = StructureMap.Load(path, out var failure)!;
        Assert.Null(failure);
        Assert.Equal([Sm], map.MsasOf(Slot));
        Assert.Equal([Sm], map.MsasOf(Template));
        Assert.Equal((StructureMap.Template, StructureMap.InflectionClass), (map.KindOf(Template), map.KindOf(parentClass)));
        Assert.Equal([Root], map.MsasOf(Class));
        Assert.Equal([Root], map.MsasOf(parentClass));
        Assert.Equal([Form(Sm)], map.FormsOf(parentClass));
        Assert.Equal((Class, Verb, 1), (map.StemClassOf(Root), map.PosOf(Root), map.SlotCountOf(Sm)));
        Assert.Equal([Verb, Noun], map.PosChain(Verb));
        Assert.Equal([Class, parentClass], map.ClassChain(Class));
        Assert.Equal([Class], map.ClassChain(Class, new Dictionary<string, string?> { [Class] = null }));
        Assert.Equal((Class, G(0x777)), (map.DefaultClassOf(Verb), Assert.Single(map.RulesNaming(Class))));
        Assert.Empty(map.RulesNaming(G(0x778)));
        Assert.Equal([Class], map.ClassesListedBy(Form(Sm)));
    }

    [Fact]
    public void ADraftIsReadFromTheProjectStoreByNameAndTheOperationsNameTheirObjects()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid entryId = default, formId = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var stem = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = stem;
            form.Form.set_String(cache.DefaultVernWs, "tuig");
            var alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(alternate);
            alternate.MorphTypeRA = stem;
            alternate.Form.set_String(cache.DefaultVernWs, "tinuig");
            formId = alternate.Guid;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "retire-alt", "Retire alt"), TestActors.Person).Succeeded);
        var removed = ProposalCommands.ComposeIntent(new(path, "0.1.0", "retire-alt", "compose-remove-alternate-form",
            JsonSerializer.Serialize(new { entry = CanonicalId.FromGuid(entryId).Value, form = CanonicalId.FromGuid(formId).Value })), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var read = DraftSteps.Read(path, "retire-alt");
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var step = Assert.Single(read.Value!);
        Assert.Equal("lexical/lexEntry/removeAlternateForm", step.Kind);
        Assert.Equal(entryId.ToString("D"), DraftSteps.GuidOf(step.Target));
        Assert.Equal([formId.ToString("D")], step.Ids["form"]);

        Assert.True(ProposalCommands.Label(new LabelRequest(path, "0.1.0", "retire-alt", "Retire an alternate form")).Succeeded);
        Assert.True(DraftRationale.Write(path, "0.1.0", "retire-alt", "The alternate form is a misspelling that no text uses, so retiring it loses no word.").Succeeded);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, "0.1.0", "retire-alt"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var asProposal = DraftSteps.Read(path, finalized.Value!.ProposalId);
        Assert.True(asProposal.Succeeded, asProposal.Refusal?.Message);
        var proposalStep = Assert.Single(asProposal.Value!);
        Assert.Equal((step.Kind, step.Target), (proposalStep.Kind, proposalStep.Target));
        Assert.Equal(step.Ids["form"], proposalStep.Ids["form"]);

        var missing = DraftSteps.Read(path, "no-such-draft");
        Assert.False(missing.Succeeded);
        Assert.Equal(RefusalCodes.QueryDraftUnreadable, missing.Refusal!.Code);
    }
}
