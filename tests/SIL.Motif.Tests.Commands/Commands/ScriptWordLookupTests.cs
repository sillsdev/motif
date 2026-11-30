using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Single-word answers resolve a script word through the one pasted-word rule and open a project copy only when they must.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class ScriptWordLookupTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-script-lookup-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AWhyNotInASingleVernacularProjectOpensNoBaselineCopyAndAsksTheParserTheWordAsTyped()
    {
        var path = Capture(withScript: false);
        var invoker = new RecordingInvoker();
        ScriptSpellingLookup.CopiesOpened = 0;

        WhyNotQuery.Explain(new WhyNotRequest(path, "kibak", ["kib,ak"]), invoker, CancellationToken.None);

        Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);
        Assert.Equal(["kibak"], invoker.Words);
    }

    [Fact]
    public void AWhyNotNamingAScriptSpellingAsksTheParserTheDefaultSpelling()
    {
        var path = Capture(withScript: true);
        var invoker = new RecordingInvoker();
        ScriptSpellingLookup.CopiesOpened = 0;

        WhyNotQuery.Explain(new WhyNotRequest(path, "தமிழ்", ["kib,ak"]), invoker, CancellationToken.None);

        Assert.Equal(1, ScriptSpellingLookup.CopiesOpened);
        Assert.Equal(["phonemic"], invoker.Words);
    }

    [Theory]
    [InlineData("scriptonly", "unresolvedWords")]
    [InlineData("தத", "unresolvedWords")]
    [InlineData("shared", "ambiguousWords")]
    public void AWhyNotNamingAScriptWordWithNoDefaultFormOrTwoOwnersIsRefusedAndNeverReachesTheParser(string word, string fact)
    {
        var path = Capture(withScript: true);
        var invoker = new RecordingInvoker();

        var outcome = WhyNotQuery.Explain(new WhyNotRequest(path, word, ["kib,ak"]), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.words-unresolved", outcome.Refusal!.Code);
        Assert.True(outcome.Refusal.Facts.ContainsKey(fact));
        Assert.Empty(invoker.Words);
    }

    private string Capture(bool withScript)
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            if (!withScript)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var systems = cache.ServiceLocator.WritingSystems;
                    foreach (var other in systems.VernacularWritingSystems.Where(ws => ws.Handle != cache.DefaultVernWs).ToArray())
                    {
                        systems.CurrentVernacularWritingSystems.Remove(other);
                        systems.VernacularWritingSystems.Remove(other);
                    }
                });
            if (withScript)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    cache.ServiceLocator.WritingSystemManager.GetOrSet("ta", out var tamil);
                    var systems = cache.ServiceLocator.WritingSystems;
                    systems.VernacularWritingSystems.Add(tamil);
                    systems.CurrentVernacularWritingSystems.Add(tamil);
                    var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                    var both = factory.Create(TsStringUtils.MakeString("phonemic", cache.DefaultVernWs));
                    both.Form.set_String(tamil.Handle, "தமிழ்");
                    factory.Create(TsStringUtils.MakeString("scriptonly", tamil.Handle));
                    foreach (var owner in new[] { "ownera", "ownerb" })
                        factory.Create(TsStringUtils.MakeString(owner, cache.DefaultVernWs)).Form.set_String(tamil.Handle, "shared");
                });
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, Guid.NewGuid().ToString("N")));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    private sealed class RecordingInvoker : IPanGlossInvoker
    {
        public List<string> Words { get; } = [];

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.WhyNot whyNot) Words.Add(whyNot.Word);
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Refused(1, string.Empty, string.Empty, "test"));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
