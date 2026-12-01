using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// An alternate form with an environment is listed before the entry's lexeme form, and Hermit Crab blocks a later allomorph
/// wherever an earlier one's environment holds, so the Dry Run warns, naming the entry, both forms and the context.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AllomorphBlockWarningTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly ILexEntry _entry;

    public AllomorphBlockWarningTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor,
            () => _entry.LexemeFormOA!.Form.set_String(_cache.DefaultVernWs, "wapo"));
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private IMoStemAllomorph AddAlternate(string text)
    {
        IMoStemAllomorph form = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            form = _cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            _entry.AlternateFormsOS.Add(form);
            form.MorphTypeRA = _entry.LexemeFormOA!.MorphTypeRA;
            form.Form.set_String(_cache.DefaultVernWs, text);
        });
        return form;
    }

    private IPhEnvironment AddEnvironment(string pattern)
    {
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            environment = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(pattern, _cache.DefaultVernWs);
        });
        return environment;
    }

    private void Link(IMoStemAllomorph form, IPhEnvironment environment) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => form.PhoneEnvRC.Add(environment));

    private static OperationEnvelope AddEnvironmentOp(IMoStemAllomorph form, IPhEnvironment environment) => new(CanonicalId.Mint(),
        MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv, target: CanonicalId.FromGuid(form.Guid),
        after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(environment.Guid).Value }));

    private IReadOnlyList<string> Warnings(IMoStemAllomorph touched, IPhEnvironment environment) =>
        ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                [AddEnvironmentOp(touched, environment)])).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    [Fact]
    public void AnAlternateWithAnEnvironmentBlocksTheUnconditionedFormWhereItHolds()
    {
        var alternate = AddAlternate("wepo");
        var warning = Assert.Single(Warnings(alternate, AddEnvironment("/ w _ po #")));

        Assert.Contains("'wepo'", warning, StringComparison.Ordinal);
        Assert.Contains("'wapo'", warning, StringComparison.Ordinal);
        Assert.Contains("'/ w _ po #'", warning, StringComparison.Ordinal);
        Assert.Contains(_entry.HeadWord.Text!, warning, StringComparison.Ordinal);
        Assert.Contains("same environment", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordFinalEnvironmentOnAnAlternateOfAVerbBlocksTheFullFormStem()
    {
        var alternate = AddAlternate("asil");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor,
            () => _entry.LexemeFormOA!.Form.set_String(_cache.DefaultVernWs, "asilim"));

        var warning = Assert.Single(Warnings(alternate, AddEnvironment("/ _ #")));

        Assert.Contains("'asilim'", warning, StringComparison.Ordinal);
        Assert.Contains("'/ _ #'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnvironmentOnAnAlternateListedAfterAnUnconditionedAlternateDoesNotWarn()
    {
        AddAlternate("wapo2");
        var conditioned = AddAlternate("wepo");

        // The lexeme form, listed last, is still blocked; the earlier unconditioned alternate is not.
        var warnings = Warnings(conditioned, AddEnvironment("/ w _ po #"));

        var warning = Assert.Single(warnings);
        Assert.Contains("blocks 'wapo'", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("'wapo2'", warning.Replace("'wepo'", ""), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnconditionedFormWithItsOwnAlternateSharingTheEnvironmentDoesNotWarn()
    {
        var environment = AddEnvironment("/ w _ po #");
        Link(AddAlternate("wapo"), environment);
        var alternate = AddAlternate("wepo");

        Assert.Empty(Warnings(alternate, environment));
    }

    [Fact]
    public void ALaterFormWithADifferentEnvironmentIsNotCalledLessSpecific()
    {
        var touched = AddAlternate("wepo");
        Link(AddAlternate("wipo"), AddEnvironment("/ _ m"));

        var warnings = Warnings(touched, AddEnvironment("/ _ n"));

        Assert.DoesNotContain(warnings, warning => warning.Contains("less specific", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, warning => warning.Contains("'wipo'", StringComparison.Ordinal) &&
            warning.Contains("blocks 'wipo'", StringComparison.Ordinal));
    }
}
