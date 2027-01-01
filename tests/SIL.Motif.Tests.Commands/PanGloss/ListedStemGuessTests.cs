using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Worker.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands.PanGloss;

/// <summary>The project setting <c>[parser] refuse-listed-stem-guesses</c>.</summary>
public sealed class ListedStemGuessTests : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("motif-listed-stem-");
    private readonly string _project;
    private readonly string _parser;

    public ListedStemGuessTests()
    {
        Directory.CreateDirectory(_folder);
        _project = Path.Combine(_folder, "Koro.fwdata");
        _parser = Path.Combine(_folder, "parser");
        File.WriteAllText(_project, "<languageproject />");
        File.WriteAllText(_parser, "fake parser");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static void TurnOn(string project) => File.WriteAllText(
        Path.ChangeExtension(project, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");

    [Fact]
    public void OffIsTheDefaultAndRendersNothingNew()
    {
        Assert.False(ListedStemGuesses.RefusedFor(_project));
        Assert.False(ProjectConfiguration.Defaults().RefuseListedStemGuesses);
        Assert.DoesNotContain("listed", ProjectConfigurationFile.Render(ProjectConfiguration.Defaults()));
        TurnOn(_project);
        Assert.True(ListedStemGuesses.RefusedFor(_project));
        var read = new ProjectConfigurationReader().Read(new ProjectLocator(_project, "motif"));
        Assert.Contains("refuse-listed-stem-guesses = true", ProjectConfigurationFile.Render(read));
    }

    [Fact]
    public void AProjectWithoutRootGuessingTakesNoOption()
    {
        File.WriteAllText(_project, "<languageproject><ParserParameters><Uni>&lt;ParserParameters&gt;&lt;HC&gt;" +
            "&lt;GuessRoots&gt;false&lt;/GuessRoots&gt;&lt;/HC&gt;&lt;/ParserParameters&gt;</Uni></ParserParameters></languageproject>");
        TurnOn(_project);
        Assert.False(ListedStemGuesses.GuessesRoots(_project));
        Assert.False(ListedStemGuesses.RefusedFor(_project));
    }

    [Fact]
    public void AHeldSettingIsReadOnce()
    {
        using (ListedStemGuesses.Hold(_project))
        {
            TurnOn(_project);
            Assert.False(ListedStemGuesses.RefusedFor(_project));
        }
        Assert.True(ListedStemGuesses.RefusedFor(_project));
    }

    // Recorded from the key formulas without the setting, for a parser file holding "fake parser".
    [Fact]
    public void OffLeavesEveryKeyAsItWas()
    {
        using var invoker = new PanGlossInvoker(_parser).ForProject(_project);
        Assert.Equal(ParserFileDigest, invoker.ExecutableSha256);
        Assert.Equal(ParserFileDigest, ListedStemGuesses.ParserKeyFor(_project, _parser));
        Assert.Equal(ResumeKeyBefore, ParseResumeStore.Key("sha256:source", invoker.ExecutableSha256!, Request()));
        Assert.Equal(IndexIdentityBefore, Index(refused: false).Identity);
    }

    [Fact]
    public void OnAndOffNeverShareASavedAnswer()
    {
        TurnOn(_project);
        using var invoker = new PanGlossInvoker(_parser).ForProject(_project);
        var on = invoker.ExecutableSha256!;
        var off = BatchInvocationEvidence.DigestFile(_parser);

        Assert.NotEqual(off, on);
        Assert.True(ListedStemGuesses.OnlySettingDiffers(off, on));
        Assert.True(ListedStemGuesses.NamesFile(on, _parser));
        Assert.NotEqual(ParseResumeStore.Key("sha256:source", off, Request()), ParseResumeStore.Key("sha256:source", on, Request()));
        Assert.NotEqual(Index(refused: false).Identity, Index(refused: true).Identity);
    }

    [Fact]
    public void AStoredParseMadeWithTheOtherSettingNamesTheSetting()
    {
        var off = BatchInvocationEvidence.DigestFile(_parser);
        var on = ListedStemGuesses.ParserKey(off, true);
        foreach (var (stored, current) in new[] { (off, on), (on, off) })
        {
            var facts = new ReuseInvocationFacts(stored, "1", GrammarExportFormats.FwData, null, ParserWorkLimit.Default, 1000, false, null);
            var refusal = StoredParseRules.HeaderRefusal(facts, current, "1", GrammarExportFormats.FwData, [], new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default), null);
            Assert.Contains(ListedStemGuesses.SettingName, refusal);
        }
    }

    [Fact]
    public void GrammarCoverageAndComparisonKeepTheTwoApart()
    {
        var off = Invocation(BatchInvocationEvidence.DigestFile(_parser));
        var on = Invocation(ListedStemGuesses.ParserKey(off.ExecutableBytesSha256, true));

        Assert.NotEqual(GrammarCoverageAssessment.ParserId(off), GrammarCoverageAssessment.ParserId(on));
        Assert.Equal(GrammarCoverageAssessment.LimitsId(off), GrammarCoverageAssessment.LimitsId(on));
    }

    [Fact]
    public void ATrialMadeWithTheOtherSettingNeedsAnotherTry()
    {
        var standing = TrialStanding.From(JobStatus.Completed, TrialFreshness.ListedStemSettingChanged);

        Assert.Equal(TrialStandingKind.NeedsAnotherTry, standing.Kind);
        Assert.Equal(TrialStaleReason.ListedStemSettingChanged, standing.Reason);
    }

    private static BatchInvocationEvidence Invocation(string parser) => new("invocation", "source", "source-hash", parser,
        "words", "words-hash", "tsv", "tsv-hash", "stderr", "stderr-hash", null, ParserWorkLimit.Default, 1)
        { ExecutableVersion = "1" };

    // Every place that starts a word parse has to say which project's setting it follows.
    [Fact]
    public void NoSourceFileStartsAParseWithoutTheSetting()
    {
        var sources = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Replace('\\', '/').Split('/').Any(part => part is "bin" or "obj"))
            .ToDictionary(path => Path.GetRelativePath(RepositoryRoot(), path).Replace('\\', '/'), File.ReadAllText);

        string Named(string file) => sources.Single(source => Path.GetFileName(source.Key) == file).Value;

        // These parse no word: a grammar check, a digest, why-not (which says so), generate and a version read.
        var plain = new[] { "GrammarCheckQuery.cs", "PanGlossGrammarDigest.cs", "WhyNotQuery.cs",
            "GenerateBatchQuery.cs", "TrialStoredParses.cs" };
        // The runner's one invoker is bound to each project when that project's jobs are built.
        var boundPerProject = new[] { "Program.cs", "InCommandJobs.cs", "MarkedScreenSource.cs" };
        var unbound = sources
            .Where(source => !plain.Concat(boundPerProject).Contains(Path.GetFileName(source.Key)))
            .Where(source => CallSites(source.Value, "new PanGlossInvoker(")
                .Any(site => !Regex.IsMatch(site.After, @"^\s*\.(ForProject|WithListedStemRefusal)\(")))
            .Select(source => source.Key).ToArray();
        Assert.Empty(unbound);
        var targetTyped = sources
            .Where(source => Regex.IsMatch(source.Value, @"\bPanGlossInvoker\s+\w+\s*=\s*new\("))
            .Select(source => source.Key).ToArray();
        Assert.Empty(targetTyped);
        Assert.Contains("shared.ForProject(project.FullFwDataPath)", Named("ProjectJobHandlers.cs"));

        // Direct RunUnadmittedAsync calls must only come from the index builder (which sets RefuseListedStemGuesses).
        var unadmitted = sources
            .Where(source => Regex.IsMatch(source.Value, @"\bRunUnadmittedAsync\("))
            .Select(source => Path.GetFileName(source.Key)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["PanGlossIndexBuilder.cs", "PanGlossInvoker.cs"], unadmitted);

        // The parse index and the resident parser build their own command lines.
        var indexCalls = sources.Values.SelectMany(text => ConstructorCalls(text, "new PanGlossIndexBuilder(")).ToArray();
        Assert.NotEmpty(indexCalls);
        Assert.All(indexCalls, call => Assert.True(TopLevelCommas(call) >= 2,
            $"PanGlossIndexBuilder call omits the listed-stem setting: {call}"));
        // Every BatchBuilder call, including NoBuildIndexBuilder, must pass projectPath.
        var batchBuilders = sources
            .Where(source => !source.Key.EndsWith("RealizesQuery.cs", StringComparison.Ordinal))
            .SelectMany(source => CallSites(source.Value, "BatchBuilder(")
                .Select(site => (source.Key, site.Arguments)))
            .ToArray();
        Assert.NotEmpty(batchBuilders);
        Assert.All(batchBuilders, call => Assert.True(TopLevelCommas(call.Arguments) >= 2,
            $"BatchBuilder call in {call.Key} omits projectPath: {call.Arguments}"));
        var serving = sources.Where(source => source.Value.Contains("[\"serve\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["WarmPanGlossPool.cs"], serving.Select(source => Path.GetFileName(source.Key)));
        Assert.Contains("AddListedStemRefusal(serveArguments", serving[0].Value);
        // PanGlossSurface only checks which command a request names; it starts nothing.
        Assert.Equal(["PanGlossInvoker.cs", "PanGlossSurface.cs"],
            sources.Where(source => source.Value.Contains(".AddArguments(", StringComparison.Ordinal))
                .Select(source => Path.GetFileName(source.Key)).Order(StringComparer.Ordinal));
        Assert.Contains("AddListedStemRefusal(startInfo.ArgumentList", Named("PanGlossInvoker.cs"));
    }

    private static IEnumerable<(string Before, string Arguments, string After)> CallSites(string source, string marker)
    {
        var at = 0;
        while ((at = source.IndexOf(marker, at, StringComparison.Ordinal)) >= 0)
        {
            var start = at + marker.Length;
            var depth = 1;
            var index = start;
            while (index < source.Length && depth > 0)
            {
                if (source[index] == '(') depth++;
                else if (source[index] == ')') depth--;
                index++;
            }
            var beforeStart = Math.Max(0, at - 80);
            yield return (source[beforeStart..at], source[start..(index - 1)], source[index..]);
            at = index;
        }
    }

    private static IEnumerable<string> ConstructorCalls(string source, string marker) =>
        CallSites(source, marker).Select(site => site.Arguments);

    private static int TopLevelCommas(string arguments)
    {
        var depth = 0;
        var commas = 0;
        foreach (var ch in arguments)
        {
            if (ch == '(') depth++;
            else if (ch == ')') depth--;
            else if (ch == ',' && depth == 0) commas++;
        }
        return commas;
    }

    private const string ParserFileDigest = "sha256:654126dcba2b4b06646f0786f36f749dc6eb3e1dce8ac185af7851ab59473580";
    private const string ResumeKeyBefore = "70b6195a141f405a4edbc09e5c2a58571eb12d741ff4b9713f16b69ab1d65698";
    private const string IndexIdentityBefore = "sha256:f5d425cef09cef8ae888404f44584fd9065e1eaaeb01952a4ce3b904e1be5c87";

    private PanGlossRequest.Batch Request() => new(_project, ["k"], null, ParserWorkLimit.Default) { CollectAnalyses = true };

    [Fact]
    public void NoBuildIndexBuilderSeparatesRefusedAndPlainIndexIdentities()
    {
        var limits = new ParseLimitsUsed(ParserWorkLimit.Default, null, "default");
        var plain = new NoBuildIndexBuilder(() => new PanGlossIndexBuilder(_parser, limits, refusesListedStemGuesses: false));
        TurnOn(_project);
        var refused = new NoBuildIndexBuilder(() => new PanGlossIndexBuilder(_parser, limits,
            ListedStemGuesses.RefusedFor(_project)));

        Assert.False(plain.CanBuild);
        Assert.False(refused.CanBuild);
        Assert.NotEqual(plain.Identity, refused.Identity);
    }

    private PanGlossIndexBuilder Index(bool refused) =>
        new(_parser, new ParseLimitsUsed(ParserWorkLimit.Default, null, "default"), refused);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln"))) directory = directory.Parent;
        return directory!.FullName;
    }
}
