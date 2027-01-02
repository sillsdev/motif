using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Lexicon;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Import commands declare the composers they run and refuse agents when any declared composer is person-only.</summary>
public sealed class ImportPersonOnlyGateTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-import-person-only-");
    private readonly string _project;

    public ImportPersonOnlyGateTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project.fwdata");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void LexiconDocumentImportRefusesAnAgentWhenAuthorLexicalEntryIsPersonOnly()
    {
        const string verb = "compose-author-lexical-entry";
        var file = Path.Combine(_root, "lexicon.json");
        File.WriteAllText(file, "{}");
        using var declared = PersonOnly(verb);

        var agent = LexiconDocumentImport.Run(new(_project, file, "draft"), TestActors.Mcp);
        AssertRefused(agent.Refusal, verb);

        var autonomous = LexiconDocumentImport.Run(new(_project, file, "draft", Autonomous: true), TestActors.Person);
        AssertRefused(autonomous.Refusal, verb);

        var stage = ProposalCommands.StageLexiconDocument(_project, "draft", "lexicon.json", 1,
            _ => throw new InvalidOperationException("Must not run."), TestActors.Mcp);
        AssertRefused(stage.Refusal, verb);

        var person = LexiconDocumentImport.Run(new(_project, file, "draft"), TestActors.Person);
        Assert.NotEqual(RefusalCodes.AgentHumanOnly, person.Refusal?.Code);
    }

    [Theory]
    [InlineData("compose-author-lexical-entry")]
    [InlineData("compose-author-variant-entry")]
    [InlineData("compose-author-alternate-form")]
    [InlineData("compose-delete-sense")]
    public void RecordImportRefusesAnAgentWhenAnyUnderlyingComposerIsPersonOnly(string verb)
    {
        var file = Path.Combine(_root, "entry.fw.md");
        File.WriteAllText(file, "---\nrecord: lex-entry\n---\n");
        var dir = Path.Combine(_root, "records");
        Directory.CreateDirectory(dir);
        using var declared = PersonOnly(verb);

        var single = RecordImportCommand.Run(new(_project, file, DraftName: "draft"), TestActors.Mcp);
        AssertRefused(single.Refusal, verb);

        var folder = RecordImportCommand.Run(new(_project, null, DraftName: "draft", DirPath: dir), TestActors.Mcp);
        AssertRefused(folder.Refusal, verb);

        var autonomous = RecordImportCommand.Run(new(_project, file, DraftName: "draft", Autonomous: true), TestActors.Person);
        AssertRefused(autonomous.Refusal, verb);

        var stage = ProposalCommands.StageRecordImport(_project, "draft", JsonSerializer.SerializeToElement(new { }),
            (_, _) => throw new InvalidOperationException("Must not run."),
            _ => JsonSerializer.SerializeToElement(new { }), TestActors.Mcp);
        AssertRefused(stage.Refusal, verb);

        var person = RecordImportCommand.Run(new(_project, file, DraftName: "draft"), TestActors.Person);
        Assert.NotEqual(RefusalCodes.AgentHumanOnly, person.Refusal?.Code);
    }

    [Theory]
    [InlineData("compose-author-wordform")]
    [InlineData("compose-edit-analysis-decision")]
    public void WordDecisionImportRefusesAnAgentWhenAnyUnderlyingComposerIsPersonOnly(string verb)
    {
        var file = Path.Combine(_root, "decisions.jsonl");
        File.WriteAllText(file, "{}\n");
        using var declared = PersonOnly(verb);

        var agent = WordDecisionCommands.Import(new(_project, file, "LST", "draft"), TestActors.Mcp);
        AssertRefused(agent.Refusal, verb);

        var person = WordDecisionCommands.Import(new(_project, file, "LST", "draft"), TestActors.Person);
        Assert.NotEqual(RefusalCodes.AgentHumanOnly, person.Refusal?.Code);
    }

    [Fact]
    public void ComposeStepsIntoDraftChecksRunsComposersEvenWhenStepHasNoOwnedName()
    {
        const string verb = "compose-author-lexical-entry";
        using var declared = PersonOnly(verb);
        var step = new ProposalCommands.ComposeStep(null, "UnownedImportStep",
            (_, _) => throw new InvalidOperationException("The step must not be built."),
            RunsComposers: [verb]);

        var outcome = ProposalCommands.ComposeStepsIntoDraft(null, new ProjectLocator(_project, "unused"), "draft",
            [step], TestActors.Mcp, unsaved: true);

        AssertRefused(outcome.Refusal, verb);
    }

    private static void AssertRefused(Refusal? refusal, string verb)
    {
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusal?.Code);
        Assert.Contains(verb, refusal!.Message);
    }

    private static Declaration PersonOnly(string verb)
    {
        ProposalCommands.MadeUpPersonOnlyVerb.Value = verb;
        return new Declaration();
    }

    private sealed class Declaration : IDisposable
    {
        public void Dispose() => ProposalCommands.MadeUpPersonOnlyVerb.Value = null;
    }
}
