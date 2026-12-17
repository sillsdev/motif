using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Store;
using SIL.WritingSystems;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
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

        WhyNotQuery.Explain(new WhyNotRequest(path, "kibak", [FirstMorpheme()]), invoker, CancellationToken.None);

        Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);
        Assert.Equal(["kibak"], invoker.Words);
    }

    [Fact]
    public void AWhyNotNamingAScriptSpellingAsksTheParserTheDefaultSpelling()
    {
        var path = Capture(withScript: true);
        var invoker = new RecordingInvoker();
        ScriptSpellingLookup.CopiesOpened = 0;

        WhyNotQuery.Explain(new WhyNotRequest(path, "\u0BA4\u0BAE\u0BBF\u0BB4\u0BCD", [FirstMorpheme()]), invoker, CancellationToken.None);

        Assert.Equal(1, ScriptSpellingLookup.CopiesOpened);
        Assert.Equal(["phonemic"], invoker.Words);
    }

    [Theory]
    [InlineData("scriptonly", "unresolvedWords")]
    [InlineData("\u0BA4\u0BA4", "unresolvedWords")]
    [InlineData("shared", "ambiguousWords")]
    public void AWhyNotNamingAScriptWordWithNoDefaultFormOrTwoOwnersIsRefusedAndNeverReachesTheParser(string word, string fact)
    {
        var path = Capture(withScript: true);
        var invoker = new RecordingInvoker();

        var outcome = WhyNotQuery.Explain(new WhyNotRequest(path, word, [FirstMorpheme()]), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.words-unresolved", outcome.Refusal!.Code);
        Assert.True(outcome.Refusal.Facts.ContainsKey(fact));
        Assert.Empty(invoker.Words);
    }

    private string FirstMorpheme() => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).ToString();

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
            if (withScript) AddScriptWordforms(cache);
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Path.Combine(_root, Guid.NewGuid().ToString("N")));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    private static void AddScriptWordforms(LcmCache cache, string? defaultScript = "Latn", string otherTag = "ta-Taml") =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var systems = cache.ServiceLocator.WritingSystems;
            if (defaultScript is not null) systems.DefaultVernacularWritingSystem.Script = new ScriptSubtag(defaultScript);
            cache.ServiceLocator.WritingSystemManager.GetOrSet(otherTag, out var tamil);
            systems.VernacularWritingSystems.Add(tamil);
            systems.CurrentVernacularWritingSystems.Add(tamil);
            var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
            var both = factory.Create(TsStringUtils.MakeString("phonemic", cache.DefaultVernWs));
            both.Form.set_String(tamil.Handle, "\u0BA4\u0BAE\u0BBF\u0BB4\u0BCD");
            factory.Create(TsStringUtils.MakeString("scriptonly", tamil.Handle));
            foreach (var owner in new[] { "ownera", "ownerb" })
                factory.Create(TsStringUtils.MakeString(owner, cache.DefaultVernWs)).Form.set_String(tamil.Handle, "shared");
        });

    [Fact]
    public void ASavedSelectionRefusesUnresolvedAndAmbiguousScriptWordsLikePastedWords()
    {
        using var cache = pristine.NewScratch();
        AddScriptWordforms(cache);
        var summary = ProjectSummaryReader.Read(cache);

        NamedSelectionRecord Saved(params string[] words) => new("Default", [], words,
            "2026-10-31T00:00:00Z", "2026-10-31T00:00:00Z", SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), 1);
        var unresolved = CurrentEvidenceQuery.ResolveSelection(summary, Saved("scriptonly"));
        var ambiguous = CurrentEvidenceQuery.ResolveSelection(summary, Saved("shared"));
        var resolved = CurrentEvidenceQuery.ResolveSelection(summary, Saved("\u0BA4\u0BAE\u0BBF\u0BB4\u0BCD", "qa"));

        Assert.Equal("selection.words-unresolved", unresolved.Refusal!.Code);
        Assert.Equal("selection.words-unresolved", ambiguous.Refusal!.Code);
        Assert.True(ambiguous.Refusal.Facts.ContainsKey("ambiguousWords"));
        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        Assert.Equal(["phonemic", "qa"], resolved.Value!.Selection.Words.OrderBy(word => word, StringComparer.Ordinal));
    }

    [Fact]
    public void TheScriptWordIndexSurvivesTheBaselineSummaryJsonAndASingleVernacularSummaryOmitsIt()
    {
        using var scripted = pristine.NewScratch();
        AddScriptWordforms(scripted);
        var summary = ProjectSummaryReader.Read(scripted);
        var again = JsonSerializer.Deserialize<ProjectSummarySnapshot>(JsonSerializer.Serialize(summary))!;

        Assert.NotNull(again.ScriptWords);
        Assert.Equal(summary.ScriptWords!.ScriptCodes, again.ScriptWords.ScriptCodes);
        Assert.Equal(summary.ScriptWords.Resolved, again.ScriptWords.Resolved);
        Assert.Equal(summary.ScriptWords.Unresolved, again.ScriptWords.Unresolved);
        Assert.Equal(summary.ScriptWords.Ambiguous.Keys, again.ScriptWords.Ambiguous.Keys);
        Assert.Contains(ScriptWordIndex.UnicodeScriptOf(0x0BA4), again.ScriptWords.ScriptCodes);
        Assert.Equal(35, ScriptWordIndex.UnicodeScriptOf(0x0BA4));
        Assert.Equal(25, ScriptWordIndex.UnicodeScriptOf('q'));

        using var single = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(single.ActionHandlerAccessor, () =>
        {
            var systems = single.ServiceLocator.WritingSystems;
            foreach (var other in systems.VernacularWritingSystems.Where(ws => ws.Handle != single.DefaultVernWs).ToArray())
            {
                systems.CurrentVernacularWritingSystems.Remove(other);
                systems.VernacularWritingSystems.Remove(other);
            }
        });
        var plain = ProjectSummaryReader.Read(single);
        Assert.Null(plain.ScriptWords);
        Assert.DoesNotContain("ScriptWords", JsonSerializer.Serialize(plain));
    }

    [Fact]
    public void ASameScriptProjectNeverRefusesAnUnknownWord()
    {
        using var cache = pristine.NewScratch();
        AddScriptWordforms(cache, "Latn", "ta-Latn");
        var index = ProjectSummaryReader.Read(cache).ScriptWords ?? ScriptWordIndex.Empty;

        var resolution = index.Apply(["\u0BA4\u0BA4", "qa"]);

        Assert.True(resolution.IsComplete);
        Assert.Equal(["\u0BA4\u0BA4", "qa"], resolution.Words);
    }

    [Fact]
    public void AnIndexWithNoDeclaredScriptNeverRefusesAnUnknownWord()
    {
        // The default writing system has no script subtag, so the index carries no script codes.
        var resolution = new ScriptWordIndex().Apply(["\u0BA4\u0BA4", "qa"]);

        Assert.True(resolution.IsComplete);
        Assert.Equal(["\u0BA4\u0BA4", "qa"], resolution.Words);
    }

    [Theory]
    [InlineData("\u0BA4\u0BA41")]
    [InlineData("\u0BA4\u0BA4\u30FC")]
    [InlineData("\u0BA4-\u0BA4")]
    public void AWordWithADigitOrACommonCharacterIsNotTreatedAsScript(string word)
    {
        var index = new ScriptWordIndex { ScriptCodes = [ScriptWordIndex.UnicodeScriptOf(0x0BA4)] };

        Assert.True(index.Apply(["\u0BA4\u0BA4"]).Unresolved.Count == 1);
        var resolution = index.Apply([word]);

        Assert.True(resolution.IsComplete);
        Assert.Equal([word], resolution.Words);
    }

    [Fact]
    public void ASingleVernacularTraceOpensNoBaselineCopy()
    {
        var path = Capture(withScript: false);
        ScriptSpellingLookup.CopiesOpened = 0;

        WordTraceQuery.Query(new WordTraceRequest(path, "kibak"), new PanGlossTracer(new RecordingInvoker()),
            CancellationToken.None, hostEvidence: false);

        Assert.Equal(0, ScriptSpellingLookup.CopiesOpened);
    }

    [Fact]
    public void ADefaultWordWithALetterOnlyTheOtherOrthographyUsesIsNeverRefused()
    {
        var path = Capture(withScript: true);
        var invoker = new RecordingInvoker();

        WhyNotQuery.Explain(new WhyNotRequest(path, "qa", [FirstMorpheme()]), invoker, CancellationToken.None);

        Assert.Equal(["qa"], invoker.Words);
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
