using System;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A disjunctive-allomorph stop names both allomorphs, their environments and the blocker's order.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class AllomorphBlockEvidenceTests(PristineProjectFixture pristine)
{
    private static string Payload(string blockedForm, string blockerForm) => $$"""
        {"kind":"allomorphBlocked",
         "failedObject":{"kind":"allomorph","id":"lex_entry:e#allo1","quality":"structural","sourceFormIds":["{{blockedForm}}"]},
         "blocker":{"kind":"allomorph","id":"lex_entry:e#allo0","quality":"structural","sourceFormIds":["{{blockerForm}}"]} }
        """;

    [Fact]
    public void TwoAlternatesOfOneFormWithDifferentEnvironmentsAreNamedWithOrderAndSentence()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(file);
        var services = cache.ServiceLocator;
        var vern = cache.DefaultVernWs;
        Guid blocker = default, blocked = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.Form.set_String(vern, "ki");
            PhEnv(cache, "/ _ V");
            PhEnv(cache, "/ _ #");
            var first = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(first);
            first.Form.set_String(vern, "ki");
            first.PhoneEnvRC.Add(cache.LangProject.PhonologicalDataOA.EnvironmentsOS[0]);
            var second = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(second);
            second.Form.set_String(vern, "ki");
            second.PhoneEnvRC.Add(cache.LangProject.PhonologicalDataOA.EnvironmentsOS[1]);
            (blocker, blocked) = (first.Guid, second.Guid);
        });

        var block = AllomorphBlockEvidence.Build(JsonDocument.Parse(Payload(blocked.ToString(), blocker.ToString())).RootElement,
            guid => AllomorphBlockEvidence.Resolve(cache.ServiceLocator.GetInstance<ICmObjectRepository>(), guid))!;

        Assert.Equal(["/ _ #"], block.Blocked.Environments);
        Assert.Equal(["/ _ V"], block.Blocker.Environments);
        Assert.Equal(2, block.Blocked.Order);
        Assert.Equal(1, block.Blocker.Order);
        Assert.Equal(3, block.Blocker.OfAllomorphs);
        Assert.Equal(blocked.ToString(), block.Blocked.FormGuid);
        Assert.Contains("allomorph ki (env / _ #) was not tried because the earlier allomorph ki (env / _ V, number 1 of 3 in its entry) matched; " +
            "HermitCrab tries an entry's allomorphs in order and uses the first that fits.", block.Sentence);
    }

    [Fact]
    public void WithoutAProjectTheStopStillNamesBothAllomorphsByTheKeysPanGlossRecorded()
    {
        var reading = WordTraceQuery.LoadDiagnostic(TraceEnvelope.Of("", $$"""
            {"type":"WordAnalysis","children":[
              {"type":"Failed","failureReason":"DisjunctiveAllomorph","failureContext":{
                "status":"captured","kind":"rejection","source":"rejection-owner","evidence":{{Payload("aaaa", "bbbb")}} },"children":[]}]}
            """)).Value!.Reading;
        var step = reading.Root.Children.Single();

        var details = string.Join("\n", TraceEvidenceDisplay.Details(step));

        Assert.Contains("Blocked allomorph: form (not read from the project), guid aaaa", details);
        Assert.Contains("Blocking allomorph, which took precedence: form (not read from the project), guid bbbb", details);
        Assert.Contains("PanGloss key lex_entry:e#allo0", details);
        Assert.Contains("was not tried because the earlier allomorph lex_entry:e#allo0 matched", details);
    }

    private static void PhEnv(LcmCache cache, string text)
    {
        var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
        cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        environment.StringRepresentation = TsStringUtils.MakeString(text, cache.DefaultVernWs);
    }
}
