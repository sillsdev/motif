using System.Text;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class RegressionSelectionEditTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-edit", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public RegressionSelectionEditTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(_project, "placeholder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private CommandOutcome<RegressionEditResponse> Add(string reason, params string[] words) =>
        RegressionSelectionCommands.Add(new AddRegressionWordsRequest(_project, words, reason, "ana"), RegressionCaller.Person);

    private CommandOutcome<RegressionEditResponse> SetAside(string reason, params string[] words) =>
        RegressionSelectionCommands.SetAside(new SetAsideRegressionWordsRequest(_project, words, reason, "ana"), RegressionCaller.Person);

    private CommandOutcome<RegressionEditResponse> Restore(params string[] words) =>
        RegressionSelectionCommands.Restore(new RestoreRegressionWordsRequest(_project, words, "ana"), RegressionCaller.Person);

    private CommandOutcome<RegressionEditResponse> Remove(string reason, params string[] words) =>
        RegressionSelectionCommands.Remove(new RemoveRegressionWordsRequest(_project, words, reason, "ana"), RegressionCaller.Person);

    private RegressionSelectionResponse Show() =>
        SelectionCommands.ReadRegression(new ReadRegressionSelectionRequest(_project)).Value!;

    private static T Ok<T>(CommandOutcome<T> outcome) where T : class
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void AddCreatesTheSelectionOnFirstUseStoresNfdAndStampsWhyAdded()
    {
        var composed = "café";
        var result = Ok(Add("a reading to keep", composed, "kitabu"));

        Assert.True(result.Created);
        Assert.Equal("add", result.Action);
        Assert.Equal([composed.Normalize(NormalizationForm.FormD), "kitabu"], result.Changed.Order(StringComparer.Ordinal));
        Assert.Empty(result.Unchanged);
        var shown = Show();
        Assert.True(shown.Exists);
        Assert.All(shown.Words, word =>
        {
            Assert.Equal("Active", word.State);
            Assert.Equal("person", word.AddedSource);
            Assert.Equal("ana", word.AddedBy);
            Assert.Equal("a reading to keep", word.AddedReason);
            Assert.False(string.IsNullOrEmpty(word.AddedUtc));
            Assert.Equal(word.Word, word.Word.Normalize(NormalizationForm.FormD));
        });
        Assert.Contains("café", shown.Words.Select(word => word.Word));
    }

    [Fact]
    public void ALaneCallerIsRecordedAsALaneNeverAPerson()
    {
        Ok(RegressionSelectionCommands.Add(new AddRegressionWordsRequest(_project, ["kitabu"], "why", "swh")));
        Assert.Equal("lane", Show().Words.Single().AddedSource);
    }

    [Fact]
    public void AddIgnoresWordsAlreadyPresentReportsThemAndKeepsTheirRecord()
    {
        Ok(Add("first", "kitabu"));
        var before = Show().Words.Single();

        var result = Ok(Add("second", "café", "café", "kitabu"));

        Assert.False(result.Created);
        Assert.Equal(["café"], result.Changed);
        Assert.Equal(["kitabu"], result.Unchanged);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(Show().Words.Single(word => word.Word == "kitabu")));
    }

    [Fact]
    public void AddWhoseWordsAreAllPresentChangesNothingAndSucceeds()
    {
        Ok(Add("first", "kitabu"));
        var result = Ok(Add("again", "kitabu"));
        Assert.Empty(result.Changed);
        Assert.Equal(["kitabu"], result.Unchanged);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AddNeedsAReasonAndCreatesNothingWithout(string reason)
    {
        var outcome = Add(reason, "kitabu");
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionInvalid, outcome.Refusal!.Code);
        Assert.False(Show().Exists);
    }

    [Fact]
    public void AddRefusesAnEmptyListAndABadWordWithoutChangingAnything()
    {
        Ok(Add("first", "kitabu"));
        Assert.False(Add("why").Succeeded);
        var bad = Add("why", "mtoto", "two words");
        Assert.False(bad.Succeeded);
        Assert.Contains("two words", bad.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(["kitabu"], Show().Words.Select(word => word.Word));
    }

    [Fact]
    public void SetAsideKeepsTheWordAndItsRecordAndRestoreReturnsItToActive()
    {
        Ok(Add("kept for -ni", "kitabu", "mtoto"));
        var added = Show().Words.Single(word => word.Word == "kitabu");

        var set = Ok(SetAside("rarely used", "kitabu"));

        Assert.Equal(["kitabu"], set.Changed);
        Assert.Equal("rarely used", set.Reason);
        var dormant = Show().Words.Single(word => word.Word == "kitabu");
        Assert.Equal("Dormant", dormant.State);
        Assert.Equal("rarely used", dormant.SetAsideReason);
        Assert.False(string.IsNullOrEmpty(dormant.SetAsideUtc));
        Assert.Equal(added.AddedReason, dormant.AddedReason);
        Assert.Equal(added.AddedUtc, dormant.AddedUtc);
        Assert.Equal(1, Show().ActiveCount);
        Assert.Equal(1, Show().DormantCount);

        var restored = Ok(Restore("kitabu"));

        Assert.Equal(["kitabu"], restored.Changed);
        Assert.Null(restored.Reason);
        var active = Show().Words.Single(word => word.Word == "kitabu");
        Assert.Equal("Active", active.State);
        Assert.Null(active.SetAsideUtc);
        Assert.Null(active.SetAsideReason);
        Assert.Equal(added.AddedReason, active.AddedReason);
    }

    [Fact]
    public void SetAsideAndRestoreRefuseAWordInTheWrongStateNamingItAndChangeNothing()
    {
        Ok(Add("kept", "alfa", "beta"));
        Ok(SetAside("rare", "beta"));

        var again = SetAside("rare", "alfa", "beta");
        Assert.False(again.Succeeded);
        Assert.Equal(RefusalCodes.SelectionRegressionWordState, again.Refusal!.Code);
        Assert.Contains("beta", again.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("Active", Show().Words.Single(word => word.Word == "alfa").State);

        var wrong = Restore("beta", "alfa");
        Assert.False(wrong.Succeeded);
        Assert.Equal(RefusalCodes.SelectionRegressionWordState, wrong.Refusal!.Code);
        Assert.Contains("alfa", wrong.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("Dormant", Show().Words.Single(word => word.Word == "beta").State);
    }

    [Fact]
    public void SetAsideRestoreAndRemoveRefuseAWordNotInTheSelectionNamingIt()
    {
        Ok(Add("kept", "alfa"));
        foreach (var outcome in new[] { SetAside("rare", "alfa", "gamma"), Restore("alfa", "gamma"), Remove("typo", "alfa", "gamma") })
        {
            Assert.False(outcome.Succeeded);
            Assert.Equal(RefusalCodes.SelectionRegressionWordNotFound, outcome.Refusal!.Code);
            Assert.Contains("gamma", outcome.Refusal.Message, StringComparison.Ordinal);
        }
        Assert.Equal(["alfa"], Show().Words.Select(word => word.Word));
        Assert.Equal("Active", Show().Words.Single().State);
    }

    [Fact]
    public void SetAsideNeedsAReason()
    {
        Ok(Add("kept", "alfa"));
        Assert.False(SetAside(" ", "alfa").Succeeded);
        Assert.Equal("Active", Show().Words.Single().State);
    }

    [Fact]
    public void RemoveDeletesTheWordReportsItsReasonAndLogsIt()
    {
        Ok(Add("kept", "alfa", "beta", "gamma"));
        Ok(SetAside("rare", "gamma"));

        var removed = Ok(Remove("not a word, a typo", "alfa", "gamma"));

        Assert.Equal(["alfa", "gamma"], removed.Changed);
        Assert.Equal("not a word, a typo", removed.Reason);
        Assert.Equal("ana", removed.By);
        Assert.Equal(["beta"], Show().Words.Select(word => word.Word));
        var log = File.ReadAllText(ProjectDiagnosticLog.PathFor(_project));
        Assert.Contains("not a word, a typo", log, StringComparison.Ordinal);
        Assert.Contains("alfa", log, StringComparison.Ordinal);
        Assert.Contains("ana", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RemoveNeedsAReasonAndDeletesNothingWithout()
    {
        Ok(Add("kept", "alfa"));
        var outcome = Remove(" ", "alfa");
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionInvalid, outcome.Refusal!.Code);
        Assert.Single(Show().Words);
    }

    [Fact]
    public void EveryEditStatesTheCountsAgainstTheLimitAndDoesNotEnforceIt()
    {
        var project = ProjectStoreCommand.Run(_project, "1.0", (database, _) =>
        {
            new RegressionSelectionRepository(database).Create(2);
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(project.Succeeded);

        var result = Ok(Add("kept", "a", "b", "c"));

        Assert.Equal(3, result.ActiveCount);
        Assert.Equal(0, result.DormantCount);
        Assert.Equal(2, result.Limit);
        Assert.Equal(-1, result.Headroom);
        var set = Ok(SetAside("rare", "c"));
        Assert.Equal((2, 1, 2, 0), (set.ActiveCount, set.DormantCount, set.Limit, set.Headroom));
    }

    [Fact]
    public void ADefaultLimitProjectReportsTheDefaultLimit()
    {
        var result = Ok(Add("kept", "a"));
        Assert.Equal((1, 5000, 4999), (result.ActiveCount, result.Limit, result.Headroom));
    }

    [Fact]
    public void TheFourEditsAreReleasedAndAgentCallableAndNameThemselvesInTheCatalog()
    {
        foreach (var name in new[] { "add", "set-aside", "restore", "remove" })
        {
            var command = CommandCatalog.All.Single(c => c.Name == "selection regression " + name);
            Assert.Equal(CommandSurface.Released, command.Surface);
            Assert.Equal(AgentClass.Draft, command.Agent);
            Assert.True(command.IsAgentTool, name);
        }
    }

    [Fact]
    public void TheEmptyProjectNoteNamesTheAddCommandTheCatalogHolds()
    {
        var note = Show().Note!;
        var add = CommandCatalog.All.Single(c => c.RequestType == typeof(AddRegressionWordsRequest)).Name;
        Assert.Contains("`" + add + " ", note, StringComparison.Ordinal);
        Assert.DoesNotContain("#", note, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTrialAssessOrApplyCodeEvenReachesTheRegressionStore()
    {
        var allowed = new[]
        {
            "RegressionSelectionRepository.cs", "RegressionSelectionCommands.cs", "SelectionCommands.cs", "NamedSelectionRepository.cs",
        };
        var offenders = Directory.EnumerateFiles(FindSourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(file => !allowed.Contains(Path.GetFileName(file)))
            .Where(file => File.ReadAllText(file).Contains("RegressionSelectionRepository", StringComparison.Ordinal))
            .Select(Path.GetFileName).ToArray();
        Assert.Empty(offenders);
    }

    [Fact]
    public void ReadingAndTheOtherSelectionVerbsLeaveTheSetAsItWas()
    {
        Ok(Add("kept", "alfa", "beta"));
        Ok(SetAside("rare", "beta"));
        var before = Show();

        Show();
        SelectionCommands.ReadDefault(new ReadDefaultSelectionRequest(_project));
        SelectionCommands.SetParsimony(new SetParsimonySelectionRequest(_project, "other", [Guid.NewGuid()]));

        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(Show()));
    }

    private static string FindSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "SIL.Motif.Commands")))
            directory = directory.Parent;
        return Path.Combine(directory!.FullName, "src");
    }
}
