using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host;
using SIL.Motif.Scripture;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An issue's size is counted from saved occurrence counts, and there is none rather than zero.</summary>
public sealed class IssueSizeCountTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-issue-size-");
    private readonly OverviewMeasuresFixture _fixture;

    public IssueSizeCountTests() => _fixture = new OverviewMeasuresFixture(_root,
        new Dictionary<string, int> { ["ba"] = 7, ["be"] = 3, ["bi"] = 1 });

    public void Dispose()
    {
        _fixture.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private (CountedIssueSize? Count, string? Why) Count(string? wordSet, string[] words, params SourceListEntry[] sources)
    {
        using var held = IssueSizes.SourcesForTests.Set(
            _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(sources));
        return IssueSizes.Count(_fixture.FwDataPath, wordSet, words);
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(Path.GetDirectoryName(_fixture.FwDataPath)!, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string CountsOf(params (string Form, int Count)[] rows) =>
        string.Concat(rows.Select(row => $"{row.Form}\t{row.Count}\n").Prepend("form\tcount\n"));

    private static SourceListEntry Types(string path) => new("T1", "Types", SourceKind.WordList, "", "", null, null, Path: path);

    [Fact]
    public void WordsAreCountedInTheDefaultSelectionWhenNoSourceIsDeclared()
    {
        var (count, why) = Count(null, ["ba", "be", "ba", "zz"]);

        Assert.Null(why);
        Assert.Equal(new CountedIssueSize(10, "Selection Default"), count);
    }

    [Fact]
    public void WordsAreCountedInTheDeclaredSourcesAndNamedByTheirIds()
    {
        Write(Path.Combine("corpora", "types.tsv"), CountsOf(("ba", 150), ("be", 25), ("bi", 6)));

        var (count, why) = Count(null, ["ba", "bi"], Types("types.tsv"));

        Assert.Null(why);
        Assert.Equal(new CountedIssueSize(156, "Sources T1"), count);
    }

    [Fact]
    public void AReviewWordSetGivesTheWordsToCount()
    {
        Write("gold.jsonl", string.Join('\n', new[] { "ba", "bi" }.Select(word => JsonSerializer.Serialize(new
        {
            caseId = "c-" + word, word, writingSystemId = "x", source = new { citation = "t" }, expectationRefs = Array.Empty<string>(),
        })).Prepend(JsonSerializer.Serialize(new { schema = "motif.review-word-set", schemaVersion = 1 }))));
        File.WriteAllText(Path.ChangeExtension(_fixture.FwDataPath, ".motif.toml"), """
            [[review-word-set]]
            id = "gold"
            name = "Gold"
            role = "reference"
            manifest = "gold.jsonl"
            """);

        var (count, why) = Count("gold", ["be"]);

        Assert.Null(why);
        Assert.Equal(8, count!.Words);
    }

    [Theory]
    [InlineData(null, "zz", "occur")]
    [InlineData("no-such-set", "ba", "no review word set")]
    [InlineData(null, null, "no word set and no words")]
    public void NothingToCountIsNoSizeWithAReason(string? wordSet, string? word, string reason)
    {
        var (count, why) = Count(wordSet, word is null ? [] : [word]);

        Assert.Null(count);
        Assert.Contains(reason, why, StringComparison.Ordinal);
    }

    [Fact]
    public void ACorpusWithoutOccurrenceCountsGivesNoSize()
    {
        Write(Path.Combine("corpora", "forms.txt"), "ba\nbe\n");

        var (count, why) = Count(null, ["ba"], Types("forms.txt"));

        Assert.Null(count);
        Assert.Contains("no occurrence counts", why, StringComparison.Ordinal);
    }
}

/// <summary>Adding an issue counts its size from the project it has already loaded.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class IssueAddSizeLoadTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-issue-size-load-");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AddingAnIssueWithWordsLoadsNoBaselineAndCountsInTheSavedProjectsSources()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            MotifIssueSchema.Create(cache);
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        Directory.CreateDirectory(_root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
        Directory.CreateDirectory(corpora);
        var counts = new[] { (Form: "ba", Count: 4) };
        File.WriteAllLines(Path.Combine(corpora, "types.tsv"), counts.Select(row => $"{row.Form}\t{row.Count}").Prepend("form\tcount"));
        // Registered after the Baseline, so only the saved project knows it.
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            SeededSourceList.AddList(cache, new SeededSourceList.Item("T1", "Types", "", "word-list", null, null, "types.tsv"));
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var loads = 0;
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            var added = IssueCommands.Add(new AddIssueRequest(path, "1.0", "Sized", Words: ["ba"]), TestActors.Person);

            Assert.True(added.Succeeded, added.Refusal?.Message);
            Assert.Equal((0, 4L, "Sources T1"), (loads, added.Value!.Item.Size ?? 0, added.Value.Item.SizeCorpus));
        }
        finally
        {
            BaselineReadCache.LoadedForTests.Value = null;
        }
    }
}
