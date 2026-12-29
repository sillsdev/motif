using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Which stored parse rows <c>guide check</c> judges the Guide's example words by.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GdrExampleCheckEvidenceTests(PristineProjectFixture pristine)
{
    private const string Kept = "zzevkept";
    private const string Trialled = "zzevtrialled";
    private const string Elsewhere = "zzevelsewhere";

    [Fact]
    public void AnUnappliedTrialsRowsAnswerNothingAndTheUnmeasuredWordNamesTheCommandThatMeasuresIt()
    {
        var path = ProjectWithExamples(Kept, Trialled);
        Record(path, "current", null, Current, Row(Kept, "analysed"));
        Record(path, "trial", CanonicalId.Mint("proposal/"), Current, Row(Kept, "no-analysis"), Row(Trialled, "analysed"));

        var findings = Check(path);

        Assert.DoesNotContain(findings, finding => finding.Code == GdrSyncCodes.ExampleNotParsing);
        var unmeasured = Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal([Trialled], unmeasured.Subjects);
        Assert.Contains("not measured", unmeasured.Message, StringComparison.Ordinal);
        Assert.Contains("assess <project> --words <file>", unmeasured.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RowsOfAnotherBaselineAnswerNothingUnlessAnApplyBoundThemToThisOne()
    {
        var path = ProjectWithExamples(Kept, Elsewhere);
        BaselineToken Other(BaselineToken current) => new(current.ProjectIdentity, "sha256:" + new string('e', 64),
            current.ProjectionVersion, current.CapturedUtc, current.BundleDigest);
        Record(path, "stale", null, Other, Row(Elsewhere, "no-analysis"));
        Record(path, "bound", CanonicalId.Mint("proposal/"), Other, Row(Kept, "no-analysis"));
        InDatabase(path, (database, baseline) =>
            new BeforeAssessmentBindingRepository(database).Bind("bound", baseline.SemanticIdentity));

        var findings = Check(path);

        Assert.Equal([Kept], Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleNotParsing).Subjects);
        Assert.Equal([Elsewhere], Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified).Subjects);
    }

    [Fact]
    public void AWordWhosePhonemeTheGrammarCannotSegmentDoesNotParse()
    {
        var path = ProjectWithExamples(Kept);
        Record(path, "current", null, Current, Row(Kept, "skipped") with
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, Kept, 0, false, false, true, [], []),
        });

        var findings = Check(path);

        Assert.Equal([Kept], Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleNotParsing).Subjects);
        Assert.DoesNotContain(findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
    }

    [Fact]
    public void ACapitalisedExampleParsedOnlyInLowercaseParses()
    {
        var path = ProjectWithExamples("Zzevcapital");
        Record(path, "current", null, Current, Row("Zzevcapital", "no-analysis"), Row("zzevcapital", "analysed"));

        Assert.Empty(Check(path));
    }

    private static BaselineToken Current(BaselineToken current) => current;

    private static AssessedWord Row(string word, string outcome) => new(word, outcome, []);

    private string ProjectWithExamples(params string[] words)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.SeedExamples(cache, words);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "gdr-evidence-root");
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        return path;
    }

    private static void InDatabase(string path, Action<MotifDatabase, BaselineToken> work)
    {
        var done = ProjectStoreCommand.Run<string>(path, MotifProductVersion.CurrentText, (database, project) =>
        {
            work(database, new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(done.Succeeded, done.Refusal?.Message);
    }

    private static void Record(string path, string id, CanonicalId? proposal, Func<BaselineToken, BaselineToken> measured,
        params AssessedWord[] rows) => InDatabase(path, (database, current) =>
    {
        if (proposal is { } trialled)
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(trialled, "intent", "{}", "proposed",
                null, null, null), TestActors.Person.Identity);
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            id, proposal, proposal is null ? null : "intent", "pangloss", AssessmentKind.Correctness.ToStoredKind(), "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("examples", [.. rows.Select(row => row.Word)]), "t", "1"),
            JsonSerializer.Serialize(measured(current), MotifJson.CreateOptions()), "o", "s", "g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(rows)));
    });

    private static IReadOnlyList<GdrSyncFinding> Check(string path)
    {
        var checkedGuide = GdrQuery.Check(new GdrCheckRequest(path, RunBlocks: false), TestActors.Person);
        Assert.True(checkedGuide.Succeeded, checkedGuide.Refusal?.Message);
        return checkedGuide.Value!.Findings
            .Where(finding => finding.Code.StartsWith("guide.example-", StringComparison.Ordinal)).ToArray();
    }
}
