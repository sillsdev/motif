using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>A reading of a project with an approved analysis keeps its identity, and its approval, through the store.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
[Trait("MotifTestLevel", "System")]
public sealed class StoredApprovedReadingTests(PristineProjectFixture pristine)
{
    [Fact]
    public void AStoredReadingStillMatchesTheApprovedAnalysisOfItsProject()
    {
        using var cache = pristine.NewScratch();
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var msa = entry.MorphoSyntaxAnalysesOC.First();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("zzApproved", cache.DefaultVernWs));
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = entry.LexemeFormOA;
            bundle.MsaRA = msa;
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
        });
        var approved = ApprovedReadingSet.Read(cache);
        var measured = new ReadingSignatureReader(cache).Capture(new ParseAnalysis(
            [new ParseMorph(entry.LexemeFormOA.Guid.ToString(), msa.Guid.ToString(), null, null)]));
        Assert.Single(approved.KeptBy(measured.Signature!));

        var root = Directory.CreateTempSubdirectory("motif-stored-approved-").FullName;
        try
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.Combine(root, "words.db")};Pooling=False");
            connection.Open();
            using (var schema = connection.CreateCommand())
            {
                schema.CommandText = MotifSchema.WordLayerDdl;
                schema.ExecuteNonQuery();
            }
            long layer;
            using (var transaction = connection.BeginTransaction())
            {
                layer = WordLayers.Write(connection, transaction, null,
                [
                    new AssessedWord("zzApproved", "analysed", [])
                    {
                        Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "zzApproved", 0, false, false,
                            false, [measured], []),
                    },
                ]);
                transaction.Commit();
            }

            var read = Assert.Single(Assert.Single(WordLayers.Read(connection, null, layer)).Morphology!.Analyses);

            Assert.Equal(measured.Signature!.Id, read.Signature!.Id);
            Assert.Equal(measured.Signature.GetCanonicalBytes(), read.Signature.GetCanonicalBytes());
            Assert.Single(approved.KeptBy(read.Signature));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
