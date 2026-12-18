using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The objects subject over phonological rules: paging, and every right-hand side written out.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class PhonologicalRuleSubjectTests(PristineProjectFixture pristine)
{
    private const int Rules = 40;

    private string ProjectWithRules()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var data = cache.LangProject.PhonologicalDataOA;
            var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
            data.PhonemeSetsOS.Add(set);
            var phonemes = new List<IPhPhoneme>();
            foreach (var letter in new[] { "n", "m", "t" })
            {
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                phoneme.Name.set_String(cache.DefaultVernWs, letter);
                var code = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(cache.DefaultVernWs, letter);
                phonemes.Add(phoneme);
            }
            IPhSimpleContextSeg Context(IPhPhoneme phoneme)
            {
                var context = services.GetInstance<IPhSimpleContextSegFactory>().Create();
                data.ContextsOS.Add(context);
                context.FeatureStructureRA = phoneme;
                return context;
            }
            for (var index = 0; index < Rules; index++)
            {
                var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
                data.PhonRulesOS.Add(rule);
                rule.Name.set_String(cache.DefaultAnalWs, $"rule {index:00}");
                rule.StrucDescOS.Add(Context(phonemes[0]));
                var rhs = rule.RightHandSidesOS.Single();
                rhs.StrucChangeOS.Add(Context(phonemes[1]));
                if (index == 0)
                {
                    var second = services.GetInstance<IPhSegRuleRHSFactory>().Create();
                    rule.RightHandSidesOS.Add(second);
                    second.StrucChangeOS.Add(Context(phonemes[2]));
                }
            }
        });
        loader.Save(cache);
        return file;
    }

    private static JsonObject Read(string file, string select, int? limit = null)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "objects", "file:" + file, "class is phonological_rule", select,
            Limit: limit ?? SIL.Motif.Contract.Responses.ResultPaging.DefaultLimit), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void DetailPagesAreCutAtTheReadBudgetAndTheCursorReachesEveryRule()
    {
        var file = ProjectWithRules();
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "objects", "file:" + file, "class is phonological_rule", "label,+detail",
                Cursor: cursor), TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            var page = outcome.Value!;
            var rows = page["rows"]!.AsArray();
            Assert.NotEmpty(rows);
            seen.AddRange(rows.Select(row => row!["label"]!.GetValue<string>()));
            pages++;
            cursor = page["nextCursor"]?.GetValue<string>();
            Assert.Null(page["truncated"]);
            Assert.True(Encoding.UTF8.GetByteCount(page.ToJsonString()) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes + 2048);
        } while (cursor is not null && pages < 100);

        Assert.True(pages > 1, "40 rules with detail should not fit one 8 KB page");
        Assert.Equal(Rules, seen.Count);
        Assert.Equal(Rules, seen.Distinct().Count());
    }

    [Fact]
    public void NotationWritesEveryOutputOfAMultipleRightHandSideRule()
    {
        var file = ProjectWithRules();

        var rows = Read(file, "label,notation,+detail", 40)["rows"]!.AsArray();

        var multiple = rows.Single(row => row!["label"]!.GetValue<string>() == "rule 00")!;
        Assert.Equal("n → m; n → t", multiple["notation"]!.GetValue<string>());
        Assert.Equal("n → m; n → t", multiple["detail"]!["notation"]!.GetValue<string>());
        Assert.Equal("n → m", rows.Single(row => row!["label"]!.GetValue<string>() == "rule 01")!["notation"]!.GetValue<string>());
    }
}
