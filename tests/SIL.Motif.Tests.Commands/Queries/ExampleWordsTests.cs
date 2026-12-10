using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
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
            Example(sub, "baha lisan");
            Example(sense, null);
        });
        new FwDataProjectLoader().Save(cache);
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
            Assert.Equal(["baha\t2", "kaon\t2", "lisan\t1"], File.ReadAllLines(read.Value!.Path));
            Assert.Null(read.Value.Set);
            var header = read.Value.ExamplesHeader!;
            Assert.Equal(3, (int)header["sentences"]!);
            Assert.Equal(2, (int)header["sentencesWithWords"]!);
            Assert.Equal(3, (int)header["wordTypes"]!);
            Assert.Equal(5, (int)header["tokens"]!);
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
}
