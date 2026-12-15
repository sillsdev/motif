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
    ];

    private static readonly string[] ModuleFiles = ["ApplyAdmission.cs", "AutonomousTrialGate.cs"];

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

    [Theory]
    [InlineData("PendingChangesWorkflow.cs")]
    [InlineData("ProposalCommands.cs")]
    [InlineData("ApplyAuthorization.cs")]
    public void EveryApplyDoorAndReviewAsksTheModule(string file)
    {
        var path = Directory.EnumerateFiles(Source("SIL.Motif.Commands"), file, SearchOption.AllDirectories).Single();
        Assert.Contains("ApplyAdmission.Check(", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRulesRunInTheOrderAnAgentSees()
    {
        Assert.Equal(["pending-changes", "person-approvals", "uncited", "retire-approved", "missing-guide",
            "answers-held-by-trial", "receipt-matches", "autonomous-trial-green"], ApplyAdmission.RuleNames);
    }
}
