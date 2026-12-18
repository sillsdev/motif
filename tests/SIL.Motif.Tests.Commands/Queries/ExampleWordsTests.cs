using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ExampleWordsTests(PristineProjectFixture pristine)
{
    private string ProjectWithExamples()
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            var sub = services.GetInstance<ILexSenseFactory>().Create();
            sense.SensesOS.Add(sub);
            void Example(ILexSense owner, string? text)
            {
                var example = services.GetInstance<ILexExampleSentenceFactory>().Create();
                owner.ExamplesOS.Add(example);
                if (text is not null) example.Example.set_String(cache.DefaultVernWs, TsStringUtils.MakeString(text, cache.DefaultVernWs));
            }
            Example(sense, "kaon baha, kaon.");
            Example(sub, "baha lisan kaonan");
            Example(sense, null);
            var other = services.GetInstance<ILexExampleSentenceFactory>().Create();
            sense.ExamplesOS.Add(other);
            other.Example.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("english only words", cache.DefaultAnalWs));
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return cache.ProjectId.Path;
    }

    [Fact]
    public void ExamplesBecomeAWordListSplitAtPunctuationWithTokenCountsAndAHeader()
    {
        var project = ProjectWithExamples();

        var read = WordsSubject.ReadProjectWords(project, null, true, out var folder);
        try
        {
            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.Equal(["baha\t2", "kaon\t2", "kaonan\t1", "lisan\t1"], File.ReadAllLines(read.Value!.Path));
            Assert.Null(read.Value.Set);
            var header = read.Value.ExamplesHeader!;
            Assert.Equal(4, (int)header["sentences"]!);
            Assert.Equal(1, (int)header["skippedOtherWritingSystem"]!);
            Assert.Equal(2, (int)header["sentencesWithWords"]!);
            Assert.Equal(4, (int)header["wordTypes"]!);
            Assert.Equal(6, (int)header["tokens"]!);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void InExamplesIsAWordSourceThatNeedsAProjectLikeTexts()
    {
        var given = WordsSubject.Source(new SubjectQueryRequest("p.fwdata", "words", In: "examples"));
        Assert.True(given.Succeeded);
        Assert.True(given.Value!.Examples);
        Assert.True(given.Value.Texts);

        var refused = WordsSubject.Source(new SubjectQueryRequest(null, "words", In: "examples"));
        Assert.False(refused.Succeeded);
        Assert.Contains("--project", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PairsReadTheExamplesAndTheDefaultSourceIsNeverExamples()
    {
        var project = ProjectWithExamples();

        var pairs = WordsSubject.RunPairs(new SubjectQueryRequest(project, "words", In: "examples", Pair: "suffix", X: "an"), null, TestActors.Person);
        Assert.True(pairs.Succeeded, pairs.Refusal?.Message);
        Assert.Equal(1, (int)pairs.Value!["pair"]!["pairs"]!);

        var byDefault = WordsSubject.Source(new SubjectQueryRequest(project, "words"));
        Assert.True(byDefault.Succeeded);
        Assert.False(byDefault.Value!.Examples);
    }

    [Fact]
    public void AllomorphAttestationReadsTheExamplesWordList()
    {
        var project = ProjectWithExamples();
        string? seen = null;

        AllomorphAttestation.Collect(project, null, "examples", ReadSubjects.Entries, TestActors.Person, default, request =>
        {
            seen = File.ReadAllText(request.CorpusPath!);
            return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal("test.stop", FailureReason.InvalidArgument, "stop"));
        });

        Assert.Equal("baha\t2\nkaon\t2\nkaonan\t1\nlisan\t1\n", seen);
    }
}
