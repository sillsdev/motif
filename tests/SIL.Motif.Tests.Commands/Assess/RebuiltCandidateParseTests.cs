using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>
/// A candidate is rebuilt for every Trial of a Proposal that creates objects. Taking over an earlier Trial's parses
/// relies on the rebuilt candidate having the same grammar digest and on a stored reading still naming its objects.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
[Trait("MotifTestLevel", "System")]
public sealed class RebuiltCandidateParseTests(PristineProjectFixture pristine) : IDisposable
{
    private const string NewStem = "kita";
    private readonly string _root = MachineScope.UniqueScratch("motif-rebuild-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    [RealParserFact]
    public async Task ARebuiltCandidateHasTheSameDigestAndItsStoredReadingsSignAgain()
    {
        var (basePath, proposal) = ProposalAddingAStem();
        var parser = PanGlossExecutable.TryLocate()!;
        var first = Rebuild(basePath, proposal, "first");
        var second = Rebuild(basePath, proposal, "second");

        var firstDigest = await PanGlossGrammarDigest.ReadAsync(parser, first);
        Assert.NotNull(firstDigest);
        Assert.Equal(firstDigest, await PanGlossGrammarDigest.ReadAsync(parser, second));

        var stored = await ParseAndStore(parser, first);
        var readings = Assert.Single(stored).Morphology!.Analyses;
        Assert.NotEmpty(readings);
        var createdEntry = proposal.Operations
            .Single(operation => operation.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value.ToGuid();

        using var rebuilt = new FwDataProjectLoader().LoadScratchCopy(second);
        var reader = new ReadingSignatureReader(rebuilt);
        var entry = (ILexEntry)rebuilt.ServiceLocator.ObjectRepository.GetObject(createdEntry);
        foreach (var reading in readings)
        {
            var signed = reader.CaptureVerified(reading with { Signature = null });
            Assert.NotNull(signed.Signature);
            Assert.Equal(reading.Signature, signed.Signature);
        }
        Assert.Contains(readings, reading => reading.Morphs.Any(morph =>
            Guid.TryParse(morph.Form, out var form) && form == entry.LexemeFormOA.Guid));
    }

    private (string Path, Proposal Proposal) ProposalAddingAStem()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "k", "i", "t", "a", "m", "o", "f", "b");
        IPartOfSpeech category = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
            category.Name.set_String(cache.DefaultAnalWs,
                TsStringUtils.MakeString("Noun", cache.DefaultAnalWs));
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var operations = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(NewStem,
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs),
            CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem), "seat",
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, CanonicalId.FromGuid(category.Guid))));
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0", ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, operations);
        return (cache.ProjectId.Path, proposal);
    }

    // The candidate as a Trial prepares it: a Dry Run on a file copy, then saved.
    private string Rebuild(string basePath, Proposal proposal, string name)
    {
        var loader = new FwDataProjectLoader();
        var cache = new ScratchCacheFactory(loader).CreateFromFileCopy(basePath, Path.Combine(_root, name));
        using var scratch = DryRunScratch.Adopt(cache, "rebuild test");
        ProposalDryRunner.Run(scratch, PrerequisiteExecutionPlan.Create(proposal, Array.Empty<Proposal>(),
            ProjectAppliedLog.ReadAll(cache).Select(entry => entry.ProposalId).ToArray()));
        var candidate = scratch.PeekCache();
        loader.Save(candidate);
        return MachineScope.FullPath(candidate.ProjectId.Path);
    }

    private async Task<IReadOnlyList<AssessedWord>> ParseAndStore(string parser, string candidate)
    {
        var workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(Path.Combine(workerRoot, "assessment-runs"));
        Directory.CreateDirectory(Path.Combine(workerRoot, "assessment-sources"));
        MachineDatabase.Open(workerRoot).Dispose();
        var project = new ProjectLocator(candidate, "rebuild");
        var databasePath = Path.Combine(_root, "rebuild.motif.db");
        using var database = MotifDatabase.OpenOwned(databasePath, project, MotifSchema.CurrentSchema,
            new Version(1, 0));
        using var invoker = new PanGlossInvoker(parser);
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(workerRoot), databasePath), invoker);
        var scope = new AssessmentScope.Words([NewStem], [AssessmentKind.Coverage], TimeSpan.FromSeconds(30),
            ParserWorkLimit.Default);
        var produced = Assert.Single(await assessor.ProduceAsync(scope, Path.GetDirectoryName(candidate)!,
            CancellationToken.None));
        using var lease = produced.ArtifactLease;
        var record = AssessmentMaterial.ToWordRecord(produced, "assessment/rebuild", null, null, PanGlossAssessor.AssessorName,
            "{}", "scope", "baseline",
            new AssessmentSubject.Words(Selection.Create("rebuild", [NewStem]), "none", "1"));
        var repository = new AssessmentRepository(database);
        repository.Record(record);
        return repository.ReadWords(record.AssessmentId, null);
    }
}
