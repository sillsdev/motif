using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A word named in the script vernacular whose wordform has no default spelling is refused by name, not dropped.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class UnresolvedScriptWordsCliTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-unresolved-words-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AssessRefusesAScriptWordWhoseWordformHasNoDefaultSpellingAndNamesIt()
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.ServiceLocator.WritingSystemManager.GetOrSet("ta", out var tamil);
                var systems = cache.ServiceLocator.WritingSystems;
                systems.VernacularWritingSystems.Add(tamil);
                systems.CurrentVernacularWritingSystems.Add(tamil);
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                    TsStringUtils.MakeString("scriptonly", tamil.Handle));
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var words = Path.Combine(_root, "words.txt");
        File.WriteAllLines(words, ["scriptonly"]);

        var run = await CliProcess.RunAsync(_root, null, true, "assess", path, "--words", words, "--json");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("selection.words-unresolved", run.Output + run.Error);
        Assert.Contains("scriptonly", run.Output + run.Error);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
