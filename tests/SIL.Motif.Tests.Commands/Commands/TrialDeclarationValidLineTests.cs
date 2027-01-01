using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Lines that are right, which the check before a parse must let through. One wrong line in each call proves it judged.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class TrialDeclarationValidLineTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private const string Accented = "cafe\u0301";
    private readonly string _root = MachineScope.UniqueScratch("motif-declaration-valid-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    [Fact]
    public void AnIdTheDraftCreatesIsNotRefused()
    {
        var (path, parser) = Project("created");
        string category, stem, vernacular, analysis;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            category = Id(pristine.Seed.PartOfSpeechId);
            stem = Id(MoMorphTypeTags.kguidMorphStem);
            vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        }
        var draft = ProposalCommands.New(new(path, Version, "created", "Created"), TestActors.Person);
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "created", "compose-author-lexical-entry",
            $$$"""{"form":"Ana","formWs":"{{{vernacular}}}","morphType":"{{{stem}}}","gloss":"Ana","analysisWs":"{{{analysis}}}","msa":{"kind":"stem","category":"{{{category}}}"}}"""),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var created = Operations(path, draft.Value!.ProposalId).Select(operation => operation.EntityId?.Value)
            .OfType<string>().ToArray();
        Assert.NotEmpty(created);

        OnlyTheWrongLineIsRefused(path, draft.Value.ProposalId, parser,
            lost: created.SelectMany(id => new[] { "@allomorph:" + id, "@msa:" + id, "@entry:" + id }));
    }

    [Theory]
    [InlineData("compose-delete-lexical-entry")]
    [InlineData("compose-merge-lexical-entries")]
    public void AnIdOfAnEntryTheDraftDeletesOrMergesIsNotRefused(string verb)
    {
        var (path, parser) = Project("gone");
        var seed = pristine.Seed;
        var draft = ProposalCommands.New(new(path, Version, "gone", "Gone"), TestActors.Person);
        var intent = verb == "compose-delete-lexical-entry"
            ? $$"""{"entry":"{{Id(seed.SecondEntryId)}}"}"""
            : $$"""{"entry":"{{Id(seed.SecondEntryId)}}","into":"{{Id(seed.FirstEntryId)}}"}""";
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "gone", verb, intent), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        // A reading only the merged grammar has cannot be judged, so a merge leaves this line alone.
        var losses = verb == "compose-merge-lexical-entries"
            ? new[] { "sag\tsha256:" + new string('a', 64) } : null;

        OnlyTheWrongLineIsRefused(path, draft.Value!.ProposalId, parser,
            lost: ["@entry:" + Id(seed.SecondEntryId), "@allomorph:" + Id(seed.SecondLexemeFormId)], losses: losses);
    }

    [Fact]
    public void AReadingOfTheBaselineAWordInAnotherSpellingAndAnUnparsedWordAreNotRefused()
    {
        var (path, parser) = Project("spelled");
        Guid msa;
        ParseAnalysis analysis;
        string identity;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            msa = entry.MorphoSyntaxAnalysesOC.First().Guid;
            analysis = new ParseAnalysis([new ParseMorph(pristine.Seed.FirstLexemeFormId.ToString("D"),
                msa.ToString("D"), null, null)]);
            identity = new ReadingSignatureReader(cache).Capture(analysis).Signature!.Id;
        }
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new[] { "sag", Accented }.Select(word => new
            {
                word,
                outcome = "complete",
                analyses = new[] { System.Text.Json.JsonSerializer.SerializeToElement(analysis, ParseMorphEvidence.JsonOptions) },
            }).ToArray(),
        });
        var first = ProposalCommands.New(new(path, Version, "measure", "Measure"), TestActors.Person);
        var measured = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, Version, first.Value!.ProposalId,
            Words: ["sag", Accented]), _root, parser, CancellationToken.None);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        var draft = ProposalCommands.New(new(path, Version, "lines", "Lines"), TestActors.Person);

        var message = OnlyTheWrongLineIsRefused(path, draft.Value!.ProposalId, parser,
            lost:
            [
                "cause\treason", "", "@msa:" + Id(msa), "@entry:" + Id(pristine.Seed.FirstEntryId),
                "@allomorph:" + Id(pristine.Seed.FirstLexemeFormId), "@reading:" + identity, "neverparsed", "SAG", "",
            ],
            losses:
            [
                "analysisId\tword", "", identity + "\tsag", identity + "\t" + Accented.Normalize(),
                identity + "\tSag", identity + "\tneverparsed", "\tsag", "",
            ],
            wrongLoss: "sha256:" + new string('b', 64) + "\t" + Accented.Normalize());

        Assert.Contains("expect_loss line", message, StringComparison.Ordinal);

        // The Before side may parse again under a shorter limit, or read supplied Assessments: no stored id decides.
        var unsure = "sag\tsha256:" + new string('c', 64);
        foreach (var change in new Func<EnqueueTrialRequest, EnqueueTrialRequest>[]
        {
            request => request with { Limits = SIL.Motif.Commands.Queries.CheckCommand.DefaultLimits() with
                { PerWordLimit = TimeSpan.FromMilliseconds(50) } },
            request => request with { BaselineAssessmentIds = ["assessment/none"] },
        })
            OnlyTheWrongLineIsRefused(path, draft.Value.ProposalId, parser, lost: [], losses: [unsure],
                change: change);
    }

    private (string Path, string Parser) Project(string name)
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, name), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        return (path, parser);
    }

    private static IReadOnlyList<SIL.Motif.Contract.Model.OperationEnvelope> Operations(string path, string proposal)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return TrialTouchedWords.LoadProposal(database, proposal)!.Operations;
    }

    // The wrong line is a lost-reading cause unless a wrong loss line is given.
    private string OnlyTheWrongLineIsRefused(string path, string proposal, string parser,
        IEnumerable<string> lost, IReadOnlyList<string>? losses = null, string? wrongLoss = null,
        Func<EnqueueTrialRequest, EnqueueTrialRequest>? change = null)
    {
        static string Reasoned(string line) => line.Length == 0 || line.Contains('\t') ? line : line + "\tintended";
        var causes = lost.Select(Reasoned).ToList();
        if (wrongLoss is null) causes.Add("@entry:" + CanonicalId.Mint().Value + "\tintended");

        var request = new EnqueueTrialRequest(path, Version, proposal)
        {
            ExpectedLostReadings = causes,
            ExpectedLosses = wrongLoss is null ? losses : [.. losses ?? [], wrongLoss],
        };
        var trial = TrialWorkflow.Enqueue(change?.Invoke(request) ?? request, _root, parser, CancellationToken.None);

        Assert.Equal(RefusalCodes.TrialDeclarationLinesInvalid, trial.Refusal?.Code);
        Assert.True(trial.Refusal!.Message.StartsWith("1 declaration line ", StringComparison.Ordinal),
            trial.Refusal.Message);
        return trial.Refusal.Message;
    }
}
