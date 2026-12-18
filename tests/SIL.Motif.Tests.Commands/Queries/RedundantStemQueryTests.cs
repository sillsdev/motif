using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The redundant, redundant-of, redundancy and bases columns of the entries subject: a stem that is another stem plus a derivational affix.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class RedundantStemQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _file = pristine.CopyProjectFile();
    private RichGrammar? _rich;
    private Guid _strong, _mismatch, _prefixed, _bothOrders, _plain;

    public void Dispose() { }

    private RichGrammar Setup()
    {
        if (_rich is not null) return _rich;
        var rich = _rich = RichGrammarFixture.Add(_file);
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        var services = cache.ServiceLocator;
        var types = services.GetInstance<IMoMorphTypeRepository>();
        var pos = services.GetInstance<IPartOfSpeechRepository>().AllInstances().ToList();
        var noun = pos.Single(p => p.Name.get_String(cache.DefaultAnalWs).Text == "SeededNoun");
        var verb = services.GetInstance<IPartOfSpeechRepository>().GetObject(rich.Verb);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ILexEntry Stem(string form, string? gloss, IPartOfSpeech? category)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphStem);
                lexeme.Form.set_String(cache.DefaultVernWs, form);
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = category;
                if (gloss is not null)
                {
                    var sense = services.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(sense);
                    sense.Gloss.set_String(cache.DefaultAnalWs, gloss);
                    sense.MorphoSyntaxAnalysisRA = msa;
                }
                return entry;
            }

            // The fixture has base motifstem (noun, "Seeded Stém") and suffix motifder (noun to verb).
            _strong = Stem(RichGrammarFixture.StemForm + RichGrammarFixture.DerivationForm, "seeded stem (verbal)", verb).Guid;
            _mismatch = Stem(RichGrammarFixture.StemForm + RichGrammarFixture.DerivationForm, null, noun).Guid;
            _plain = Stem("motifunrelated", "other", noun).Guid;
            var prefix = services.GetInstance<ILexEntryFactory>().Create();
            var prefixForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            prefix.LexemeFormOA = prefixForm;
            prefixForm.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphPrefix);
            prefixForm.Form.set_String(cache.DefaultVernWs, "pre-");
            var derivation = services.GetInstance<IMoDerivAffMsaFactory>().Create();
            prefix.MorphoSyntaxAnalysesOC.Add(derivation);
            derivation.FromPartOfSpeechRA = noun;
            derivation.ToPartOfSpeechRA = verb;
            _prefixed = Stem("pre" + RichGrammarFixture.StemForm, null, verb).Guid;
            // A suffix-typed affix never matches in front of a base.
            _bothOrders = Stem(RichGrammarFixture.DerivationForm + RichGrammarFixture.StemForm, null, verb).Guid;
        });
        loader.Save(cache);
        return rich;
    }

    private JsonObject Read(string where, string? select = null, string? group = null)
    {
        Setup();
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, where, select, group, Limit: 200), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static string[] Ids(JsonObject answer) => [.. answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];

    [Fact]
    public void RedundantFindsEveryStemThatIsABasePlusADerivationalAffixInTheRightOrder()
    {
        var rich = Setup();
        var ids = Ids(Read("redundant is true"));
        Assert.Equivalent(new[] { Id(_strong), Id(_mismatch), Id(_prefixed) }, ids);
        Assert.DoesNotContain(Id(_plain), ids);
        Assert.DoesNotContain(Id(_bothOrders), ids);
        Assert.DoesNotContain(Id(rich.StemEntry), ids);
    }

    [Fact]
    public void RedundancyGradesTheCandidateByCategoryRelationAndGloss()
    {
        Setup();
        Assert.Equal([Id(_strong)], Ids(Read("redundancy = strong")));
        Assert.Equivalent(new[] { Id(_prefixed) }, Ids(Read("redundancy = category")));
        Assert.Equal([Id(_mismatch)], Ids(Read("redundancy = form")));
    }

    [Fact]
    public void RedundantOfNamesTheBaseAndBasesShowsAffixDirectionAndChecks()
    {
        var rich = Setup();
        Assert.Equal([Id(_strong)], Ids(Read("redundant-of has " + Id(rich.StemEntry) + " and redundancy = strong")));
        var row = Read("id = " + Id(_strong), select: "id,redundancy,+bases")["rows"]![0]!;
        var candidate = row["bases"]!.AsArray().Single()!;
        Assert.Equal(Id(rich.StemEntry), candidate["base"]!.GetValue<string>());
        Assert.Equal(Id(rich.DerivationEntry), candidate["affix"]!.GetValue<string>());
        Assert.Equal("suffix", candidate["direction"]!.GetValue<string>());
        Assert.Equal("match", candidate["categoryCheck"]!.GetValue<string>());
        Assert.True(candidate["glossMatch"]!.GetValue<bool>());
    }

    [Fact]
    public void ACategoryMismatchIsReportedNotFiltered()
    {
        Setup();
        var mismatched = Read("id = " + Id(_mismatch), select: "id,+bases")["rows"]![0]!["bases"]!.AsArray().Single()!;
        Assert.Equal("from-only", mismatched["categoryCheck"]!.GetValue<string>());
        Assert.False(mismatched["glossMatch"]!.GetValue<bool>());
        var row = Read("id = " + Id(_prefixed), select: "id,+bases")["rows"]![0]!;
        Assert.Equal("pre", row["bases"]!.AsArray().Single()!["affixForm"]!.GetValue<string>());
        Assert.Equal("prefix", row["bases"]!.AsArray().Single()!["direction"]!.GetValue<string>());
    }
}
