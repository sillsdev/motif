using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A rule that names a phoneme the parser skips still loads in the pinned parser, which reports the dropped
/// rule part, and Motif lists that report as dropped grammar.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class DanglingPhonemeRealParserTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = MachineScope.Scratch(
        "SIL.Motif.DanglingPhonemeRealParserTests", Guid.NewGuid().ToString("N"));

    [SIL.Motif.Tests.Parser.RealParserFact]
    public void ARuleNamingAPhonemeWithNoRepresentationLoadsAndItsDroppedPartIsDroppedGrammar()
    {
        Directory.CreateDirectory(_root);
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
                var phonemes = new List<IPhPhoneme>();
                foreach (var spelling in new[] { "t", "a", null, "+" })
                {
                    var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                    set.PhonemesOC.Add(phoneme);
                    phonemes.Add(phoneme);
                    if (spelling is null) continue;
                    var code = services.GetInstance<IPhCodeFactory>().Create();
                    phoneme.CodesOS.Add(code);
                    code.Representation.set_String(cache.DefaultVernWs, spelling);
                }
                services.GetInstance<ILexEntryFactory>().Create(
                    services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
                    TsStringUtils.MakeString("tata", cache.DefaultVernWs), "gloss",
                    new SandboxGenericMSA { MsaType = MsaType.kStem });
                var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
                var first = services.GetInstance<IPhSimpleContextSegFactory>().Create();
                rule.StrucDescOS.Add(first);
                first.FeatureStructureRA = phonemes[0];
                var dangling = services.GetInstance<IPhSimpleContextSegFactory>().Create();
                rule.StrucDescOS.Add(dangling);
                dangling.FeatureStructureRA = phonemes[2];
            });
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var fwDataPath = NewLangProjFixture.FwDataPath(_root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), Path.Combine(_root, "motif"));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);

        var check = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath));
        Assert.True(check.Succeeded, check.Refusal?.Message);
        foreach (var finding in check.Value!.Findings)
            output.WriteLine($"{finding.Code} | {finding.Severity} | {finding.Description}");

        var dropped = DroppedGrammarClassifier.Classify(check.Value, new GrammarCheckResponse([], HasBaseline: true),
            new HashSet<Guid>());
        Assert.Contains(dropped.Introduced, item => item.Code == "grammar.rule.node-dropped" && item.Listed);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
