using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>A judgment staged by a closure step keeps random ids, so two fresh Drafts never share an entity id.</summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class JudgmentDraftIdentityTests : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch(nameof(JudgmentDraftIdentityTests), Guid.NewGuid().ToString("N"));

    [Fact]
    public void TwoFreshDraftsRecordingDifferentNegativesShareNoEntityOrOperationId()
    {
        Directory.CreateDirectory(_root);
        string path, writingSystem, recordType;
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            NotebookJudgmentFixture.InitializeReservedField(cache);
            ICmPossibility type = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var notebook = cache.LangProject.ResearchNotebookOA;
                var list = notebook.RecTypesOA ?? cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                notebook.RecTypesOA = list;
                type = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                list.PossibilitiesOS.Add(type);
                type.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Reviewed negative", cache.DefaultAnalWs));
            });
            recordType = CanonicalId.FromGuid(type.Guid).Value;
            writingSystem = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }

        var ids = new List<HashSet<string>>();
        foreach (var name in new[] { "one", "two" })
        {
            Assert.True(ProposalCommands.New(new(path, Version, name, "Synthetic"), TestActors.Person).Succeeded);
            var staged = ParsimonyCommands.ConfirmReviewedNegative(new(path, Version, name, JsonSerializer.Serialize(new
            {
                recordTypeId = recordType, caseId = CanonicalId.FromGuid(Guid.NewGuid()).Value, writingSystem,
                form = "zazara", context = "standard dialect", target = new { kind = "surface" },
            }), ParsimonyCommands.ReviewedNegativeConfirmationPhrase), TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            ids.Add(staged.Value!.Operations.SelectMany(item => new[] { item.OperationId, item.EntityId })
                .Where(id => id is not null).Cast<string>().ToHashSet());
        }

        Assert.Empty(ids[0].Intersect(ids[1]));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
