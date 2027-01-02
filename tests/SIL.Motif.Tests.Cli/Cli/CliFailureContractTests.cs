using SIL.Motif.Tests.TestFixtures;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The CLI gives a failure the MCP contract: a <c>next</c> sentence, and <c>--json</c> on every write verb.</summary>
public sealed class CliFailureContractTests
{
    [Theory]
    [InlineData(FailureReason.InvalidArgument)]
    [InlineData(FailureReason.NotFound)]
    [InlineData(FailureReason.Refused)]
    [InlineData(FailureReason.Cancelled)]
    [InlineData(FailureReason.StoppedByBudget)]
    [InlineData(FailureReason.Busy)]
    [InlineData(FailureReason.StoreInconsistent)]
    public void EveryReasonGetsASteeringSentence(FailureReason reason)
    {
        var envelope = CliNext.Envelope(reason, "It failed.");

        Assert.False(string.IsNullOrWhiteSpace(envelope.Next));
        Assert.DoesNotContain("motif_", envelope.Next, StringComparison.Ordinal);
        Assert.Equal(reason == FailureReason.Busy, envelope.RetrySafe);
    }

    [Fact]
    public void ACodeWithANextStepNamesAMotifLineNotAnMcpTool()
    {
        var help = SIL.Motif.Help.HelpCatalog.Load();
        var spec = RefusalCatalog.Specs.Values.First(candidate => candidate.Next is { } step &&
            step.Command is not (NextStep.RepeatCall or NextStep.AskPerson) && help.RefusalWhy(candidate.Code) is not null);
        var envelope = CliNext.Envelope(FailureReason.Refused, "It failed.", code: spec.Code);

        Assert.Contains("`motif " + spec.Next!.Command, envelope.Next, StringComparison.Ordinal);
        Assert.DoesNotContain("motif_", envelope.Next, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryCommandADraftOrProposalRefusalNamesIsOneTheParserAccepts()
    {
        var specs = RefusalCatalog.Specs.Values.Where(spec =>
            (spec.Code.StartsWith("draft.", StringComparison.Ordinal) || spec.Code.StartsWith("proposal.", StringComparison.Ordinal)) &&
            spec.Next is { } step && step.Command is not (NextStep.RepeatCall or NextStep.AskPerson)).ToList();
        Assert.Contains(specs, spec => spec.Code == RefusalCodes.ProposalRationaleEmpty);

        var rejected = new List<string>();
        foreach (var spec in specs)
        {
            var facts = spec.Next!.Args.Values.Where(arg => arg.Source == NextArgSource.Fact)
                .ToDictionary(arg => arg.Value, _ => "x", StringComparer.Ordinal);
            var next = CliNext.For(FailureReason.Refused, spec.Code, facts: facts);
            var line = Regex.Match(next, "`motif (" + Regex.Escape(spec.Next.Command) + "[^`]*)`(?!.*`motif )").Groups[1].Value;
            var tokens = Regex.Matches(line, "\"[^\"]*\"|<[^>]*>|\\S+").Select(match => match.Value).ToArray();
            var parsed = CliOptionParser.Parse(CommandCatalog.Find(spec.Next.Command)!.Cli!.Syntax!, tokens,
                spec.Next.Command.Split(' ').Length);
            if (line.Length == 0 || !parsed.Ok) rejected.Add(spec.Code + ": motif " + line + " -> " + parsed.Error);
        }

        Assert.Empty(rejected);
    }

    [Theory]
    [InlineData("inflection.stem-name-wrong-category")]
    [InlineData("inflection.unknown-stem-name")]
    public void AStemNameRefusalNamesHowToListStemNames(string code)
    {
        var envelope = CliNext.Envelope(FailureReason.Refused, "It failed.", code: code);

        Assert.Contains("motif query objects --where \"class is stem_name\"", envelope.Next, StringComparison.Ordinal);
        Assert.Contains("Repeat this command", envelope.Next, StringComparison.Ordinal);
    }

    [Fact]
    public void ANextStepNamingAHumanOnlyVerbAsksThePerson()
    {
        var help = SIL.Motif.Help.HelpCatalog.Load();
        var humanOnly = RefusalCatalog.Specs.Values
            .Where(spec => spec.Next is { } step && help.RefusalWhy(spec.Code) is not null &&
                CommandCatalog.All.Any(command => command.Name == step.Command && command.Agent == AgentClass.HumanOnly))
            .ToList();

        foreach (var spec in humanOnly)
        {
            var next = CliNext.For(FailureReason.Refused, spec.Code);
            Assert.Contains("Ask the person to run `motif " + spec.Next!.Command, next, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void NextIsSerializedAndOmittedWhenAbsent()
    {
        var with = ProjectionJson.Serialize(new FailureEnvelope(FailureReason.Busy, "Locked.", next: "Wait."));
        var without = ProjectionJson.Serialize(new FailureEnvelope(FailureReason.Busy, "Locked."));

        JsonAssert.HasMember(with, "next", "Wait.");
        JsonAssert.LacksKey(without, "next");
    }

    [Fact]
    public void EveryCliVerbThatChangesStateAcceptsJson()
    {
        var missing = CommandCatalog.CliCommands
            .Where(command => command.Agent != AgentClass.Read)
            .Where(command => !command.Cli!.UsageLines.Any(line => line.Contains("--json", StringComparison.Ordinal)))
            .Select(command => command.Name)
            .ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void AssessBaselineChangedAdvisesRerunningAssessWithoutClaimingDamage()
    {
        var envelope = CliNext.Envelope(FailureReason.Refused,
            "The Baseline changed while the Assessment was running.",
            code: RefusalCodes.AssessBaselineChanged);

        Assert.Equal(RefusalCodes.AssessBaselineChanged, envelope.Code);
        Assert.NotNull(envelope.Next);
        Assert.Contains("Baseline", envelope.Next, StringComparison.Ordinal);
        Assert.Contains("`motif assess <project>`", envelope.Next, StringComparison.Ordinal);
        Assert.DoesNotContain("--project", envelope.Next, StringComparison.Ordinal);
        var line = Regex.Match(envelope.Next, "`motif (assess[^`]*)`(?!.*`motif )").Groups[1].Value;
        var tokens = Regex.Matches(line, "\"[^\"]*\"|<[^>]*>|\\S+").Select(match => match.Value).ToArray();
        var parsed = CliOptionParser.Parse(CommandCatalog.Find("assess")!.Cli!.Syntax!, tokens, 1);
        Assert.True(parsed.Ok, line + " -> " + parsed.Error);
        Assert.DoesNotContain("is damaged", envelope.Next.Replace("Nothing in the project or store is damaged.", "", StringComparison.Ordinal),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Stop and tell the linguist", envelope.Next, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExitCodeSixIsDocumentedAsTheTrialLoss()
    {
        var guide = SIL.Motif.Help.HelpCatalog.Load().Entries
            .Single(entry => entry.Kind == SIL.Motif.Help.HelpEntryKind.Guide &&
                entry.Code.EndsWith("output-and-exit-codes", StringComparison.Ordinal));

        Assert.Equal(6, FailureEnvelope.TrialLossExitCode);
        Assert.Contains("`6`", guide.HelpPage, StringComparison.Ordinal);
        Assert.Contains("\"next\"", guide.HelpPage, StringComparison.Ordinal);
    }

    [Fact]
    public void ExitCodeTenIsDocumentedAsTrialHeldForReview()
    {
        var guide = SIL.Motif.Help.HelpCatalog.Load().Entries
            .Single(entry => entry.Kind == SIL.Motif.Help.HelpEntryKind.Guide &&
                entry.Code.EndsWith("output-and-exit-codes", StringComparison.Ordinal));

        Assert.Equal(10, FailureEnvelope.TrialHeldExitCode);
        Assert.Contains("`10`", guide.HelpPage, StringComparison.Ordinal);
    }

    [Fact]
    public void DraftOutOfMemoryGuidanceAgreesBeforeAndAfterSaveOnCli()
    {
        var beforeSave = CliNext.Envelope(FailureReason.Refused, "Need more memory.",
            detail: new Dictionary<string, string> { ["draftName"] = "big", ["budgetMegabytes"] = "1024" },
            code: RefusalCodes.DraftOutOfMemory);
        Assert.Contains("MOTIF_MEMORY_BUDGET", beforeSave.Next, StringComparison.Ordinal);
        Assert.Contains("smaller batch", beforeSave.Next, StringComparison.Ordinal);
        Assert.DoesNotContain("ask a person", beforeSave.Next, StringComparison.OrdinalIgnoreCase);

        var (why, next) = CliNext.Explain(new Refusal(RefusalCodes.DraftOutOfMemory, FailureReason.Refused,
            "Need more memory.",
            new Dictionary<string, string> { ["draftName"] = "big", ["budgetMegabytes"] = "1024" }));
        Assert.Contains("MOTIF_MEMORY_BUDGET", why, StringComparison.Ordinal);
        Assert.Contains("MOTIF_MEMORY_BUDGET", next, StringComparison.Ordinal);
        Assert.DoesNotContain("Do not repeat this request unchanged", next, StringComparison.Ordinal);

        var afterSave = CliNext.Envelope(FailureReason.Refused, "Saved before OOM.",
            detail: new Dictionary<string, string> { ["draftName"] = "big", ["operationCount"] = "2", ["saved"] = "true" },
            code: RefusalCodes.DraftOutOfMemory);
        Assert.Contains("was saved", afterSave.Next, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("motif show", afterSave.Next, StringComparison.Ordinal);
    }
}
