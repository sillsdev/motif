using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--what-if-draft</c> over a recorded corpus parse: exact kinds, candidates, operations not analysed and the whole corpus.</summary>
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
            null, default, new Recorded(Recording(extra)), Path.Combine(_folder, "cache"), catalog: Catalog(), structural: new StructuralInputs(steps, Structure()));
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
            null, default, new Recorded(Recording()), Path.Combine(_folder, "cache"), catalog: Catalog(),
            structural: new StructuralInputs([Step("op1", "lexical/lexEntry/remove", Entries[0])], null));
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.QueryDraftUnreadable, outcome.Refusal!.Code);
    }

    [Fact]
    public void ARemovedSlotLosesTheWordsWhoseEveryReadingUsesAnAnalysisInIt()
    {
        var report = Run([Step("op1", "grammar/partOfSpeech/deleteAffixSlots", Slot)]).Value!.WhatIfDraft!;
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Exact, StructureMap.Slot), (row.Precision, row.ObjectKind));
        Assert.Equal(["gamma"], report.Words.Where(word => word.Outcome == StructuralPrecision.Lost).Select(word => word.Word));
        Assert.Equal(["beta"], report.Words.Where(word => word.Outcome == StructuralPrecision.Reduced).Select(word => word.Word));
    }

    [Fact]
    public void AClassMergeGivesCandidatesAndNeverAnExactCount()
    {
        var report = Run([Step("op1", "grammar/moInflClass/moveToOwner", Class)]).Value!.WhatIfDraft!;
        var row = Assert.Single(report.Operations);
        Assert.Equal((StructuralPrecision.Candidate, StructureMap.InflectionClass), (row.Precision, row.ObjectKind));
        Assert.Equal(Fillers + 2, row.Candidates.Types);
        Assert.Equal(Fillers + 2, report.Candidates.Types);
        Assert.Equal((0, 0), (report.Lost.Types, report.Reduced.Types));
        Assert.All(report.Words, word => Assert.Equal(StructuralPrecision.CandidateWord, word.Outcome));
        Assert.Contains("needs parse", row.Note + report.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownOperationIsListedAsNotAnalysedAndTheOthersStillAnswer()
    {
        var report = Run(
        [
            Step("op1", "grammar/phPhonData/createPhonRules", G(0x999)),
            Step("op2", "grammar/partOfSpeech/deleteAffixSlots", Slot),
        ]).Value!.WhatIfDraft!;
        Assert.Equal(2, report.Operations.Count);
        Assert.Equal(StructuralPrecision.NotAnalysed, report.Operations[0].Precision);
        Assert.Equal("op1", report.Operations[0].OperationId);
        Assert.Equal(1, report.NotAnalysed);
        Assert.Equal(1, report.Lost.Types);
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

    [Fact]
    public void ACompoundRuleEditReportsTheWordsWithTwoStemsAsCandidates()
    {
        var report = Run([Step("op1", "grammar/moEndoCompound/setHeadLast", G(0x888))]).Value!.WhatIfDraft!;
        Assert.Equal((StructuralPrecision.Candidate, "compound"), (report.Operations[0].Precision, report.Operations[0].ObjectKind));
        Assert.Equal(["tuku"], report.Words.Select(word => word.Word));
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
            <rt class="MoStemMsa" guid="{Root}"><InflectionClass><objsur guid="{Class}" t="r" /></InflectionClass></rt>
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
        new FwDataProjectLoader().Save(cache);
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "retire-alt", "Retire alt")).Succeeded);
        var removed = ProposalCommands.ComposeIntent(new(path, "0.1.0", "retire-alt", "compose-remove-alternate-form",
            JsonSerializer.Serialize(new { entry = CanonicalId.FromGuid(entryId).Value, form = CanonicalId.FromGuid(formId).Value })));
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var read = DraftSteps.Read(path, "retire-alt");
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var step = Assert.Single(read.Value!);
        Assert.Equal("lexical/lexEntry/removeAlternateForm", step.Kind);
        Assert.Equal(entryId.ToString("D"), DraftSteps.GuidOf(step.Target));
        Assert.Equal([formId.ToString("D")], step.Ids["form"]);

        var missing = DraftSteps.Read(path, "no-such-draft");
        Assert.False(missing.Succeeded);
        Assert.Equal(RefusalCodes.QueryDraftUnreadable, missing.Refusal!.Code);
    }
}
