using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The Apply admission rules live in one module that both Apply doors and Review ask.</summary>
public sealed class ApplyAdmissionArchitectureTests
{
    // Each code, with the other files that may name it for a different verb.
    private static readonly (string Code, string[] AlsoIn)[] AdmissionCodes =
    [
        (nameof(RefusalCodes.ApplyPendingChanges), []),
        (nameof(RefusalCodes.ApplyPersonApprovalsNeedPerson), []),
        (nameof(RefusalCodes.ApplyAgentChangesUncited), []),
        (nameof(RefusalCodes.ApplyGuideSectionMissing), []),
        (nameof(RefusalCodes.GuidePatternApprovedPersonOnly), ["ProposalCommands.GuidePattern.cs"]),
        (nameof(RefusalCodes.ApplyTrialGate), ["TrialReviewCommands.cs"]),
        (nameof(RefusalCodes.ApplyGateUndeclared), []),
        (nameof(RefusalCodes.ApplyTrialBuildDiffers), []),
    ];

    private static readonly string[] ModuleFiles = ["ApplyAdmission.cs", "AutonomousTrialGate.cs", "TrialBuildCheck.cs"];

    private static string Source(string project) => Path.Combine(RepoPaths.FindRepoRoot(), "src", project);

    [Fact]
    public void NoFileOutsideTheModuleNamesAnAdmissionRefusalCode()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Source("SIL.Motif.Commands"), "*.cs", SearchOption.AllDirectories)
                     .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            var name = Path.GetFileName(file);
            if (ModuleFiles.Contains(name)) continue;
            var text = File.ReadAllText(file);
            foreach (var (code, alsoIn) in AdmissionCodes)
                if (text.Contains("RefusalCodes." + code, StringComparison.Ordinal) && !alsoIn.Contains(name))
                    offenders.Add(name + " names " + code);
        }
        Assert.Empty(offenders);
    }

    // The calls and the phases each door asks for; deleting one changes a count or a phase and fails here.
    [Theory]
    [InlineData("ProposalApplyEvaluator.cs", "ApplyAdmissionPhase.All", 2)]
    [InlineData("ProposalApplyRunner.cs", "ApplyAdmissionPhase.Standing) is { } beforeMutationRefusal", 1)]
    [InlineData("PendingChangesWorkflow.cs", "ApplyAdmissionPhase.Standing) is { } pendingRefusal", 1)]
    [InlineData("PendingChangesWorkflow.cs", "ApplyAdmissionPhase.Content) is { } admissionRefusal", 1)]
    [InlineData("ApplyAuthorization.cs", "ApplyAdmission.Check(", 1)]
    public void EveryApplyDoorAsksTheModuleForItsPhase(string file, string needle, int count)
    {
        var path = Directory.EnumerateFiles(Source("SIL.Motif.Commands"), file, SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(path);
        Assert.Equal(count, text.Split(needle).Length - 1);
        var expectedChecks = file == "PendingChangesWorkflow.cs" || file == "ProposalApplyEvaluator.cs" ? 2 : 1;
        Assert.Equal(expectedChecks, text.Split("ApplyAdmission.Check(").Length - 1);
    }

    // One write path, and every file where a Trial can authorise it asks the one build check.
    [Fact]
    public void OnlyOneFileAppliesAProposalAndEveryTrialAuthorityAsksTheBuildCheck()
    {
        var sources = Directory.EnumerateFiles(Path.Combine(RepoPaths.FindRepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToDictionary(file => Path.GetFileName(file) + "|" + file, File.ReadAllText);
        string[] Naming(string needle) => sources.Where(item => item.Value.Contains(needle, StringComparison.Ordinal))
            .Select(item => item.Key.Split('|')[0]).Order(StringComparer.Ordinal).ToArray();

        // ProposalApplyEvaluator runs the operations on a copy it never saves; only ProposalApplyRunner writes.
        Assert.Equal(["ProposalApplyEvaluator.cs", "ProposalApplyRunner.cs"], Naming("ProposalApplier.Apply(cache"));
        var verdict = sources.Single(item => item.Key.StartsWith("ApplyVerdict.cs|", StringComparison.Ordinal)).Value;
        Assert.Contains("new SavedProjectRead(project)", verdict, StringComparison.Ordinal);
        Assert.DoesNotContain("Save(", verdict, StringComparison.Ordinal);
        var evaluator = sources.Single(item => item.Key.StartsWith("ProposalApplyEvaluator.cs|", StringComparison.Ordinal)).Value;
        Assert.DoesNotContain("Save(", evaluator, StringComparison.Ordinal);
        Assert.Equal(["ApplyAuthorization.cs", "AutonomousTrialGate.cs", "PendingChangesWorkflow.cs",
                "TrialReviewCommands.cs"],
            Naming("TrialBuildCheck.Refuse"));
    }

    [Fact]
    public void TheRulesRunInTheOrderAnAgentSees()
    {
        Assert.Equal(["pending-changes", "person-approvals", "text-selected", "text-delete-person", "uncited", "retire-approved", "missing-guide",
            "answers-held-by-trial", "autonomous-trial-green"], ApplyAdmission.RuleNames);
    }
}
