using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary><c>query objects</c> reads the project's compound rules as the <c>compound_rule</c> class.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class CompoundRuleSubjectQueryTests(PristineProjectFixture pristine)
{
    private const string Columns = "id,label,kind,left-category,left-class,right-category,right-class,result-category,result-class,headedness,disabled,stratum,inflect-before-compounding,derive-before-compounding,max-apps,max-roots,+link,+guid";

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static JsonObject Read(string file, string? where, string? select = null, int? limit = 200, string? project = null)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(project, "objects", "file:" + file, where, select, Limit: limit), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static JsonObject[] Rows(JsonObject answer) => [.. answer["rows"]!.AsArray().Select(row => row!.AsObject())];

    private sealed record Seeded(Guid Endo, Guid Exo, Guid Noun, Guid Verb, Guid Class, Guid Stratum);

    private static Seeded Seed(string file, int extra = 0)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        var services = cache.ServiceLocator;
        var anal = cache.DefaultAnalWs;
        var result = default(Seeded)!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var noun = services.GetInstance<IPartOfSpeechRepository>().AllInstances().Single(pos => pos.Name.get_String(anal).Text == "SeededNoun");
            var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            verb.Name.set_String(anal, "CompoundVerb");
            var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(anal, "CompoundClass");
            var data = cache.LangProject.MorphologicalDataOA;
            var stratum = services.GetInstance<IMoStratumFactory>().Create();
            data.StrataOS.Add(stratum);
            stratum.Name.set_String(anal, "CompoundStratum");

            void Fill(IMoStemMsa msa, IPartOfSpeech category, IMoInflClass? kind = null)
            {
                msa.PartOfSpeechRA = category;
                msa.InflectionClassRA = kind;
            }

            IMoStemMsa Own() => services.GetInstance<IMoStemMsaFactory>().Create();

            var endo = services.GetInstance<IMoEndoCompoundFactory>().Create();
            data.CompoundRulesOS.Add(endo);
            endo.Name.set_String(anal, "Noun noun");
            endo.HeadLast = true;
            endo.LeftMsaOA = Own();
            Fill(endo.LeftMsaOA, noun, inflectionClass);
            endo.RightMsaOA = Own();
            Fill(endo.RightMsaOA, noun);
            endo.OverridingMsaOA = Own();
            Fill(endo.OverridingMsaOA, noun);
            endo.StratumRA = stratum;
            data.ParserParameters = CompoundRuleBeforeCompoundingParserParameters.Write(data.ParserParameters, endo.Guid,
                BeforeCompoundingOption.InflectBeforeCompounding, true);

            var exo = services.GetInstance<IMoExoCompoundFactory>().Create();
            data.CompoundRulesOS.Add(exo);
            exo.Name.set_String(anal, "Noun verb to noun");
            exo.Disabled = true;
            exo.LeftMsaOA = Own();
            Fill(exo.LeftMsaOA, noun);
            exo.RightMsaOA = Own();
            Fill(exo.RightMsaOA, verb);
            exo.ToMsaOA = Own();
            Fill(exo.ToMsaOA, noun, inflectionClass);

            for (var i = 0; i < extra; i++)
            {
                var more = services.GetInstance<IMoEndoCompoundFactory>().Create();
                data.CompoundRulesOS.Add(more);
                more.Name.set_String(anal, "Bulk rule " + i + " " + new string('x', 120));
                more.LeftMsaOA = Own();
                Fill(more.LeftMsaOA, noun);
                more.RightMsaOA = Own();
                Fill(more.RightMsaOA, noun);
                more.OverridingMsaOA = Own();
                Fill(more.OverridingMsaOA, noun);
            }
            result = new Seeded(endo.Guid, exo.Guid, noun.Guid, verb.Guid, inflectionClass.Guid, stratum.Guid);
        });
        loader.Save(cache);
        return result;
    }

    [Fact]
    public void AProjectWithNoCompoundRulesHasNoRowsAndNoWarning()
    {
        var file = pristine.CopyProjectFile();
        var answer = Read(file, "class is compound_rule");
        Assert.Empty(Rows(answer));
        Assert.Null(answer["warnings"]);
        Assert.Equal(0, answer["total"]!.GetValue<int>());
    }

    [Fact]
    public void AnEndocentricAndAnExocentricRuleCarryTheirOwnColumns()
    {
        var file = pristine.CopyProjectFile();
        var seeded = Seed(file);
        var rows = Rows(Read(file, "class is compound_rule", Columns, project: "/p/Demo.fwdata"));
        var endo = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.Endo));
        var exo = rows.Single(row => row["id"]!.GetValue<string>() == Id(seeded.Exo));
        Assert.Equal(2, rows.Length);

        Assert.Equal("Noun noun", endo["label"]!.GetValue<string>());
        Assert.Equal("endo", endo["kind"]!.GetValue<string>());
        Assert.Equal("SeededNoun", endo["leftCategory"]!.GetValue<string>());
        Assert.Equal("CompoundClass", endo["leftClass"]!.GetValue<string>());
        Assert.Equal("SeededNoun", endo["rightCategory"]!.GetValue<string>());
        Assert.Null(endo["rightClass"]);
        Assert.Equal("SeededNoun", endo["resultCategory"]!.GetValue<string>());
        Assert.Equal("right", endo["headedness"]!.GetValue<string>());
        Assert.False(endo["disabled"]!.GetValue<bool>());
        Assert.Equal("CompoundStratum", endo["stratum"]!.GetValue<string>());
        Assert.True(endo["inflectBeforeCompounding"]!.GetValue<bool>());
        Assert.False(endo["deriveBeforeCompounding"]!.GetValue<bool>());
        Assert.Equal(1, endo["maxApps"]!.GetValue<int>());
        Assert.Null(endo["maxRoots"]);
        Assert.Equal(seeded.Endo.ToString(), endo["guid"]!.GetValue<string>());
        var link = endo["link"]!.GetValue<string>();
        Assert.StartsWith("silfw://localhost/link?", link, StringComparison.Ordinal);
        Assert.Contains("compoundRuleAdvancedEdit", Uri.UnescapeDataString(link), StringComparison.Ordinal);
        Assert.Contains("Demo", Uri.UnescapeDataString(link), StringComparison.Ordinal);

        Assert.Equal("exo", exo["kind"]!.GetValue<string>());
        Assert.Equal("CompoundVerb", exo["rightCategory"]!.GetValue<string>());
        Assert.Equal("SeededNoun", exo["resultCategory"]!.GetValue<string>());
        Assert.Equal("CompoundClass", exo["resultClass"]!.GetValue<string>());
        Assert.Null(exo["headedness"]);
        Assert.True(exo["disabled"]!.GetValue<bool>());
        Assert.Null(exo["stratum"]);
        Assert.False(exo["inflectBeforeCompounding"]!.GetValue<bool>());
        Assert.Null(exo["maxApps"]);
    }

    [Fact]
    public void WhereOnKindKeepsOnlyThatKindAndOtherObjectsHaveNoKind()
    {
        var file = pristine.CopyProjectFile();
        var seeded = Seed(file);
        Assert.Equal([Id(seeded.Endo)], Rows(Read(file, "kind is endo", "id")).Select(row => row["id"]!.GetValue<string>()));
        Assert.Equal([Id(seeded.Exo)], Rows(Read(file, "class is compound_rule and kind is exo", "id")).Select(row => row["id"]!.GetValue<string>()));
        Assert.Equal([Id(seeded.Exo)], Rows(Read(file, "disabled is true", "id")).Select(row => row["id"]!.GetValue<string>()));
        var stratum = Rows(Read(file, "label is CompoundStratum", "id,kind,disabled")).Single();
        Assert.Null(stratum["kind"]);
        Assert.Null(stratum["disabled"]);
    }

    [Fact]
    public void ManyRulesStayWithinTheReadBudgetAndPageOn()
    {
        var file = pristine.CopyProjectFile();
        Seed(file, extra: 80);
        var answer = Read(file, "class is compound_rule", Columns, limit: null);
        var whole = (JsonObject)answer.DeepClone();
        whole.Remove("nextCursor");
        var text = whole.ToJsonString();
        Assert.True(Encoding.UTF8.GetByteCount(text) <= ReadBudget.Bytes, "answer is " + Encoding.UTF8.GetByteCount(text) + " bytes");
        Assert.Equal(82, answer["total"]!.GetValue<int>());
        Assert.True(Rows(answer).Length < 82);
        Assert.NotNull(answer["nextCursor"]);
    }

    [Fact]
    public void AClassNamedLikeTheKindIsNotWarnedAboutAndTheKindIsListed()
    {
        var file = pristine.CopyProjectFile();
        Seed(file);
        Assert.Null(Read(file, "class is compound_rule", "id")["warnings"]);
        var wrong = Read(file, "class is compound_rules", "id");
        Assert.Contains("compound_rule", wrong["warnings"]!.AsArray().Single()!.GetValue<string>(), StringComparison.Ordinal);
    }
}
