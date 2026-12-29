using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A pending change that is not about a wordform is checked by the check its fit evidence names.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GenericChangeFitTests(PristineProjectFixture pristine)
{
    private const string Domain = "test-generic-domain";
    private static readonly object Once = new();
    private static bool _registered;

    private static void Register()
    {
        lock (Once)
        {
            if (_registered) return;
            GenericChangeFits.Register(Domain, (_, _, _, fit) => fit.Subject == "stale" ? "The subject moved." : null);
            _registered = true;
        }
    }

    private static OperationEnvelope Operation(string domain, string subject, bool withChangeId = true)
    {
        var fit = new { generic = new GenericChangeFit(domain, subject) };
        var extensions = withChangeId
            ? JsonSerializer.SerializeToElement(new { changeId = "change-" + subject, changeFit = fit })
            : JsonSerializer.SerializeToElement(new { changeFit = fit });
        return new OperationEnvelope(CanonicalId.Mint(), "scripture/test/op", target: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { }), extensions: extensions);
    }

    [Fact]
    public void AGenericChangeFitsUnlessItsCheckSaysOtherwise()
    {
        Register();
        using var scratch = pristine.NewScratch();
        using var cache = new FwDataProjectLoader().LoadCache(scratch.ProjectId.Path);
        var fits = Operation(Domain, "WEB");
        var stale = Operation(Domain, "stale");
        var unknown = Operation("no-such-domain", "WEB");
        var proposal = new Proposal(new Dictionary<string, string> { ["scripture"] = "1.0" }, CanonicalId.Mint(),
            null, [fits, stale, unknown]);

        var results = ChangeFitPreflight.Check(cache, proposal).ToDictionary(item => item.OperationId);

        Assert.True(results[fits.OperationId.Value].StillFits);
        Assert.Equal("change-WEB", results[fits.OperationId.Value].ChangeId);
        Assert.False(results[stale.OperationId.Value].StillFits);
        Assert.Equal("The subject moved.", results[stale.OperationId.Value].Reason);
        Assert.False(results[unknown.OperationId.Value].StillFits);
        Assert.Equal(ChangeFitReasons.FingerprintMalformed, results[unknown.OperationId.Value].Reason);
    }

    [Fact]
    public void SourceChangeFitIndexMatchesDirectLookupForCreatesAndEdits()
    {
        using var scratch = pristine.NewScratch();
        using var cache = new FwDataProjectLoader().LoadCache(scratch.ProjectId.Path);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            list.Name.set_String(cache.DefaultAnalWs, SIL.Motif.Runner.Operations.ScriptureSourceFields.ListName);
            var existing = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(existing);
            existing.Abbreviation.set_String(cache.DefaultAnalWs, "EXISTING");
        });
        var createdEntity = CanonicalId.Mint();
        var missingEntity = CanonicalId.Mint();
        var create = new OperationEnvelope(CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.ScriptureSourceOperationKinds.Create,
            entityId: createdEntity,
            after: JsonSerializer.SerializeToElement(new { id = "WEB" }),
            extensions: JsonSerializer.SerializeToElement(new
            {
                changeFit = new { generic = new GenericChangeFit(SourceChangeFit.Domain, "WEB") },
            }));
        var createDuplicate = new OperationEnvelope(CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.ScriptureSourceOperationKinds.Create,
            entityId: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { id = "existing" }),
            extensions: JsonSerializer.SerializeToElement(new
            {
                changeFit = new { generic = new GenericChangeFit(SourceChangeFit.Domain, "existing") },
            }));
        var editCreated = new OperationEnvelope(CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.ScriptureSourceOperationKinds.SetName,
            target: createdEntity,
            after: JsonSerializer.SerializeToElement(new { name = "Updated" }),
            extensions: JsonSerializer.SerializeToElement(new
            {
                changeFit = new { generic = new GenericChangeFit(SourceChangeFit.Domain, "WEB") },
            }));
        var editMissing = new OperationEnvelope(CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.ScriptureSourceOperationKinds.SetName,
            target: missingEntity,
            after: JsonSerializer.SerializeToElement(new { name = "Missing" }),
            extensions: JsonSerializer.SerializeToElement(new
            {
                changeFit = new { generic = new GenericChangeFit(SourceChangeFit.Domain, "GONE") },
            }));
        var proposal = new Proposal(new Dictionary<string, string> { ["scripture"] = "1.0" }, CanonicalId.Mint(),
            null, [create, createDuplicate, editCreated, editMissing]);

        var results = ChangeFitPreflight.Check(cache, proposal).ToDictionary(item => item.OperationId);

        Assert.True(results[create.OperationId.Value].StillFits);
        Assert.False(results[createDuplicate.OperationId.Value].StillFits);
        Assert.Contains("existing", results[createDuplicate.OperationId.Value].Reason, StringComparison.Ordinal);
        Assert.True(results[editCreated.OperationId.Value].StillFits);
        Assert.False(results[editMissing.OperationId.Value].StillFits);
        Assert.Contains("GONE", results[editMissing.OperationId.Value].Reason, StringComparison.Ordinal);
    }
}
