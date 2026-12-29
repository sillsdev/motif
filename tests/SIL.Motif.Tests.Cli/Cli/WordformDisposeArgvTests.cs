using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>wordform dispose</c>, <c>wordform undispose</c> and <c>disposition show|list</c> through the CLI.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class WordformDisposeArgvTests : IDisposable
{
    private readonly string _workerRoot = MachineScope.UniqueScratch("motif-dispose-worker-");
    private readonly string _root;
    private readonly string _project;

    public WordformDisposeArgvTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_workerRoot);
        using var cache = pristine.NewScratch();
        _project = cache.ProjectId.Path;
        _root = Path.GetDirectoryName(_project)!;
    }

    public void Dispose()
    {
        try { Directory.Delete(_workerRoot, recursive: true); } catch (IOException) { }
    }

    private void NewDraft(string name, bool autonomous = false)
    {
        var actor = autonomous ? TestActors.Mcp : TestActors.Person;
        var created = ProposalCommands.New(new NewDraftRequest(_project, "1.0", name, "Dispositions"), actor);
        Assert.True(created.Succeeded, created.Refusal?.Message);
    }

    private void Apply(string draft)
    {
        Assert.True(DraftRationale.Write(_project, "1.0", draft, "CLI disposition test.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_project, "1.0", draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(_project, "1.0", finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(_root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project, "1.0", finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public void DisposeNoOpContradictionReplaceShowListAndUndisposeRunThroughTheReleasedExecutable()
    {
        NewDraft("d1");
        var first = Run("wordform", "dispose", "okay", "etc", "--project", _project, "--draft", "d1",
            "--as", "other-language", "--evidence", "quoted", "--by", "ana", "--json");
        Assert.True(first.ExitCode == 0, first.Error + first.Output);
        Assert.Equal(2, Json(first).GetProperty("recorded").GetInt32());
        Apply("d1");

        NewDraft("d2");
        var again = Json(Run("wordform", "dispose", "okay", "--project", _project, "--draft", "d2",
            "--as", "other-language", "--evidence", "quoted", "--json"));
        Assert.Equal(1, again.GetProperty("alreadyRecorded").GetInt32());

        var contradiction = Run("wordform", "dispose", "okay", "--project", _project, "--draft", "d2",
            "--as", "abbreviation", "--evidence", "x", "--json");
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), contradiction.ExitCode);
        Assert.Contains("disposition.contradiction", contradiction.Error + contradiction.Output, StringComparison.Ordinal);

        var replaced = Json(Run("wordform", "dispose", "--replace", "okay", "--project", _project, "--draft", "d2",
            "--as", "abbreviation", "--evidence", "short form", "--by", "ben", "--json"));
        Assert.Equal(1, replaced.GetProperty("replaced").GetInt32());
        Apply("d2");

        var shown = Json(Run("disposition", "show", "okay", "--project", _project, "--json"));
        Assert.Equal("abbreviation", shown.GetProperty("current").GetProperty("category").GetString());
        Assert.Equal("word-wide", shown.GetProperty("scope").GetString());
        Assert.Equal("replaced", shown.GetProperty("history")[0].GetProperty("endedKind").GetString());

        var listed = Json(Run("disposition", "list", "--project", _project, "--as", "other-language", "--format", "json"));
        Assert.Equal(1, listed.GetProperty("total").GetInt32());
        Assert.Equal("etc", listed.GetProperty("items")[0].GetProperty("form").GetString());

        NewDraft("d3");
        var cleared = Json(Run("wordform", "undispose", "etc", "Absent", "--project", _project, "--draft", "d3",
            "--reason", "wrong", "--json"));
        Assert.Equal((1, 1), (cleared.GetProperty("cleared").GetInt32(), cleared.GetProperty("notRecorded").GetInt32()));
        Apply("d3");

        var gone = Json(Run("disposition", "show", "etc", "--project", _project, "--json"));
        Assert.True(!gone.TryGetProperty("current", out var standing) || standing.ValueKind == JsonValueKind.Null);

        var text = Run("disposition", "list", "--project", _project);
        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("1 word types", text.Output, StringComparison.Ordinal);
        Assert.Contains("okay  abbreviation: short form", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AMisspellingNeedsItsIntendedFormAndAMissingEvidenceOrDraftFlagPrintsTheUsage()
    {
        NewDraft("d1");
        var noIntended = Run("wordform", "dispose", "recieve", "--project", _project, "--draft", "d1",
            "--as", "misspelling", "--evidence", "typo");
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), noIntended.ExitCode);
        Assert.Contains("--intended", noIntended.Error + noIntended.Output, StringComparison.Ordinal);

        var ok = Run("wordform", "dispose", "recieve", "--project", _project, "--draft", "d1",
            "--as", "misspelling", "--intended", "receive", "--evidence", "typo");
        Assert.True(ok.ExitCode == 0, ok.Error);

        var usage = Run("wordform", "dispose", "x", "--project", _project, "--as", "other-language");
        Assert.Equal(1, usage.ExitCode);
        Assert.Contains("wordform dispose <form>... --project <fwdata> --draft <name>", usage.Error, StringComparison.Ordinal);
        Assert.Equal(1, Run("disposition", "list", "--project", _project, "--format", "yaml").ExitCode);
        Assert.Equal(1, Run("disposition", "show", "--project", _project).ExitCode);
        Assert.Contains(CommandCatalog.All, command => command.Name == "wordform dispose");
    }

    [Fact]
    public void FromFileDryRunPerRowResultsAndTheExitCodeRunThroughTheReleasedExecutable()
    {
        var file = Path.Combine(_root, "d.tsv");
        File.WriteAllLines(file, ["form\tcategory\tevidence", "okay\tother-language\tquoted", "Bad\tplace\tx", "etc\tabbreviation\tshort"]);

        var dry = Run("wordform", "dispose", "--from-file", file, "--project", _project, "--dry-run", "--json");
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), dry.ExitCode);
        var plan = JsonDocument.Parse(dry.Output).RootElement;
        Assert.Equal((2, 1, false, true), (plan.GetProperty("added").GetInt32(), plan.GetProperty("refused").GetInt32(),
            plan.GetProperty("written").GetBoolean(), plan.GetProperty("dryRun").GetBoolean()));

        NewDraft("d1");
        var refused = Run("wordform", "dispose", "--from-file", file, "--project", _project, "--draft", "d1");
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), refused.ExitCode);
        Assert.Contains("row 3  Bad  disposition.invalid", refused.Output, StringComparison.Ordinal);
        Apply("d1");
        Assert.Equal(2, Json(Run("disposition", "list", "--project", _project, "--json")).GetProperty("total").GetInt32());

        Assert.Equal(1, Run("wordform", "dispose", "--from-file", file, "--project", _project, "--format", "yaml").ExitCode);
        Assert.Equal(1, Run("wordform", "dispose", "--from-file", file, "--project", _project, "extra").ExitCode);
    }

    [Theory]
    [InlineData("flag", "Motif assistant")]
    [InlineData("env", "Motif assistant")]
    [InlineData("none", "person")]
    public void TheRecordedDispositionIsTheAssistantsUnderAutonomousAndThePersonsOtherwise(string mode, string expected)
    {
        var draft = "d-" + mode;
        NewDraft(draft, autonomous: mode != "none");
        var arguments = new List<string>
        {
            "wordform", "dispose", "etc", "--project", _project, "--draft", draft,
            "--as", "abbreviation", "--evidence", "e",
        };
        if (mode == "flag") arguments.Add("--autonomous");
        if (mode == "none") arguments.AddRange(["--by", "ana"]);

        var recorded = RunWith(mode == "env" ? "1" : null, [.. arguments]);
        Assert.True(recorded.ExitCode == 0, recorded.Error + recorded.Output);
        Apply(draft);

        var shown = Json(Run("disposition", "show", "etc", "--project", _project, "--json"));
        Assert.Equal(expected, shown.GetProperty("current").GetProperty("recordedBy").GetString());
    }

    private static JsonElement Json(CliProcessResult run)
    {
        Assert.True(run.ExitCode == 0, run.Error + run.Output);
        return JsonDocument.Parse(run.Output).RootElement;
    }

    private CliProcessResult Run(params string[] arguments) => RunWith(null, arguments);

    private CliProcessResult RunWith(string? autonomousEnvironment, string[] arguments)
    {
        var start = CliProcess.NewStart();
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        start.Environment[MotifSettings.DeveloperCommands] = null;
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = autonomousEnvironment;
        return CliInProcess.RunStart(start);
    }
}
