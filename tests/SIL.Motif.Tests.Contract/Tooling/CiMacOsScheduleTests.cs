using System.Text;
using System.Text.RegularExpressions;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Contract.Tooling;

/// <summary>
/// Pins the permanent CI cost rule: macOS runners execute only on the single nightly schedule and manual
/// workflow dispatch, never on pull requests, merge groups, or pushes.
/// </summary>
public sealed class CiMacOsScheduleTests
{
    private static readonly Regex MacOsRunnerPattern =
        new(@"\bmacos-(?:\d+|latest)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TopLevelKeyPattern =
        new(@"^([A-Za-z0-9_-]+)\s*:(.*)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ScheduleCronPattern =
        new(@"^\s*-\s*cron\s*:\s*['""]?([^'""\r\n]+?)['""]?\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CaseBlockPattern =
        new(@"(?ms)\bcase\s+[^\r\n]+\s+in\b(.*?)\besac\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CaseArmPattern =
        new(@"(?ms)^\s*([^)\r\n]+)\)(.*?);;", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MacOsTokenPattern =
        new(@"\b(?:macos|intel)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WindowsTokenPattern =
        new(@"\bwindows\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PlanMacOsVarDefPattern =
        new(@"^\s*(?:macos|intel)\s*=\s*(?:'[^'\r\n]*'|""[^""\r\n]*"")\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PlanWindowsVarDefPattern =
        new(@"^\s*windows\s*=\s*(?:'[^'\r\n]*'|""[^""\r\n]*"")\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FixedIntegerPattern =
        new(@"^\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> AllowlistedMacOsWorkflows =
        new(["ci.yml", "mac-debug.yml"], StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void RepositoryWorkflowsRestrictMacOsRunnersToNightlyScheduleAndManualDispatch()
    {
        var workflowsDir = Path.Combine(RepoPaths.FindRepoRoot(), ".github", "workflows");
        Assert.True(Directory.Exists(workflowsDir), $"Missing workflows directory: {workflowsDir}");

        var workflows = Directory.EnumerateFiles(workflowsDir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(path => path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                           || path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(path => (FileName: Path.GetFileName(path), Content: File.ReadAllText(path)))
            .ToArray();

        var violations = ValidateWorkflows(workflows);
        Assert.True(
            violations.Count == 0,
            "Permanent CI cost rule violated (macOS runners must run only once nightly via schedule and via "
            + $"manual workflow_dispatch, never on pull_request, merge_group, or push):{Environment.NewLine}"
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void ValidatorRejectsNonAllowlistedWorkflowWithPushAndMacOsRunner()
    {
        var workflows = ValidBaselineWorkflows()
            .Append(("extra-mac.yml", """
                name: Extra Mac
                on:
                  push:
                    branches: [main]
                jobs:
                  test:
                    runs-on: macos-15
                """));

        var violations = ValidateWorkflows(workflows);
        Assert.Contains(violations, v => v.Contains("extra-mac.yml", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsPullRequestOrDefaultMatrixContainingMacOsInCiPlan()
    {
        var badCi = ValidCiYaml().Replace(
            "*) m=\"\" ;;",
            "*) m=\"$windows,$macos\" ;;",
            StringComparison.Ordinal);

        var violations = ValidateWorkflows([("ci.yml", badCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(violations, v => v.Contains("plan", StringComparison.Ordinal) && v.Contains("*)", StringComparison.Ordinal));

        var badPrCi = ValidCiYaml().Replace(
            "*) m=\"\" ;;",
            "pull_request) m=\"$windows,$macos\" ;;\n            *) m=\"\" ;;",
            StringComparison.Ordinal);

        var prViolations = ValidateWorkflows([("ci.yml", badPrCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(prViolations, v => v.Contains("pull_request", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsPullRequestOrMergeGroupMatrixContainingWindowsInCiPlan()
    {
        var badDefaultCi = ValidCiYaml().Replace(
            "*) m=\"\" ;;",
            "*) m=\"$windows\" ;;",
            StringComparison.Ordinal);

        var defaultViolations = ValidateWorkflows([("ci.yml", badDefaultCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(defaultViolations, v => v.Contains("plan", StringComparison.Ordinal) && v.Contains("windows", StringComparison.OrdinalIgnoreCase));

        var badPrCi = ValidCiYaml().Replace(
            "*) m=\"\" ;;",
            "pull_request) m=\"$windows\" ;;\n            *) m=\"\" ;;",
            StringComparison.Ordinal);

        var prViolations = ValidateWorkflows([("ci.yml", badPrCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(prViolations, v => v.Contains("pull_request", StringComparison.Ordinal) && v.Contains("windows", StringComparison.OrdinalIgnoreCase));

        var badQueueCi = ValidCiYaml().Replace(
            "merge_group) m=\"\" ;;",
            "merge_group) m=\"$windows\" ;;",
            StringComparison.Ordinal);

        var queueViolations = ValidateWorkflows([("ci.yml", badQueueCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(queueViolations, v => v.Contains("merge_group", StringComparison.Ordinal) && v.Contains("windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidatorRejectsMacOsRunnerOutsideCiPlanVariableDefinitions()
    {
        var extraJobCi = ValidCiYaml() + """

              extra-mac:
                runs-on: macos-15
            """;

        var extraJobViolations = ValidateWorkflows([("ci.yml", extraJobCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(extraJobViolations, v => v.Contains("ci.yml", StringComparison.Ordinal) && v.Contains("variable definitions", StringComparison.Ordinal));

        var directRunsOnCi = ValidCiYaml().Replace(
            "runs-on: ${{ needs.changes.outputs.code == 'false' && 'ubuntu-latest' || matrix.os }}",
            "runs-on: macos-15",
            StringComparison.Ordinal);

        var directViolations = ValidateWorkflows([("ci.yml", directRunsOnCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(directViolations, v => v.Contains("ci.yml", StringComparison.Ordinal) && v.Contains("variable definitions", StringComparison.Ordinal));

        var outsideCaseCi = ValidCiYaml().Replace(
            "echo \"matrix=[$m]\" >> \"$GITHUB_OUTPUT\"",
            "echo \"matrix=[$m,$macos]\" >> \"$GITHUB_OUTPUT\"",
            StringComparison.Ordinal);

        var outsideCaseViolations = ValidateWorkflows([("ci.yml", outsideCaseCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(outsideCaseViolations, v => v.Contains("ci.yml", StringComparison.Ordinal) && v.Contains("jobs.plan", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsMultiRunOrMultipleSchedulesInCi()
    {
        var frequentCronCi = ValidCiYaml().Replace(
            "- cron: '17 3 * * *'",
            "- cron: '0 */6 * * *'",
            StringComparison.Ordinal);

        var frequentViolations = ValidateWorkflows([("ci.yml", frequentCronCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(frequentViolations, v => v.Contains("once per day", StringComparison.Ordinal));

        var twoCronsCi = ValidCiYaml().Replace(
            "- cron: '17 3 * * *'",
            "- cron: '17 3 * * *'\n    - cron: '17 15 * * *'",
            StringComparison.Ordinal);

        var twoViolations = ValidateWorkflows([("ci.yml", twoCronsCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(twoViolations, v => v.Contains("at most one cron", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsPushTriggerOnCiOrMacDebug()
    {
        var pushCi = ValidCiYaml().Replace("pull_request:", "push:\n  pull_request:", StringComparison.Ordinal);
        var ciViolations = ValidateWorkflows([("ci.yml", pushCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(ciViolations, v => v.Contains("ci.yml", StringComparison.Ordinal) && v.Contains("push", StringComparison.Ordinal));

        var pushMacDebug = ValidMacDebugYaml().Replace(
            "on:\n  workflow_dispatch:",
            "on:\n  push:\n    branches: ['mac-debug/**']",
            StringComparison.Ordinal);
        var macDebugViolations = ValidateWorkflows([("ci.yml", ValidCiYaml()), ("mac-debug.yml", pushMacDebug)]);
        Assert.Contains(macDebugViolations, v => v.Contains("mac-debug.yml", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorRejectsMultilineFlowListPushTriggerInCiAndMacDebug()
    {
        var flowCi = """
            name: CI
            on:
              [push, pull_request]
            jobs:
              plan:
                steps:
                  - run: |
                      windows='{"os":"windows-latest","icu_rid":"win-x64"}'
                      macos='{"os":"macos-15","icu_rid":"osx-arm64"}'
                      intel='{"os":"macos-15-intel","icu_rid":"osx-x64"}'
                      case "$EVENT" in
                        merge_group) m="" ;;
                        workflow_dispatch) m="$windows,$macos,$intel" ;;
                        schedule) m="$windows,$macos" ;;
                        *) m="" ;;
                      esac
                      echo "matrix=[$m]" >> "$GITHUB_OUTPUT"
            """;

        var ciViolations = ValidateWorkflows([("ci.yml", flowCi), ("mac-debug.yml", ValidMacDebugYaml())]);
        Assert.Contains(ciViolations, v => v.Contains("ci.yml", StringComparison.Ordinal) && v.Contains("push", StringComparison.Ordinal));

        var flowMacDebug = ValidMacDebugYaml().Replace(
            "on:\n  workflow_dispatch:",
            "on:\n  [push, workflow_dispatch]",
            StringComparison.Ordinal);
        var macDebugViolations = ValidateWorkflows([("ci.yml", ValidCiYaml()), ("mac-debug.yml", flowMacDebug)]);
        Assert.Contains(macDebugViolations, v => v.Contains("mac-debug.yml", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorIgnoresCommentsAndNonRunnerMacOsMentions()
    {
        var helperWorkflow = """
            name: Helper
            on: push
            jobs:
              linux:
                runs-on: ubuntu-22.04
                steps:
                  # Previously tested on macos-15 before cost restriction.
                  - name: Check patch and runner expression
                    if: runner.os == 'macOS'
                    run: echo "tools/patches/sil-icu-macos-malloc-header.patch"
            """;

        var violations = ValidateWorkflows(ValidBaselineWorkflows().Append(("helper.yml", helperWorkflow)));
        Assert.Empty(violations);
    }

    internal static IReadOnlyList<string> ValidateWorkflows(IEnumerable<(string FileName, string Content)> workflows)
    {
        var list = workflows.ToList();
        var violations = new List<string>();

        foreach (var (fileName, rawContent) in list)
        {
            var stripped = StripYamlComments(rawContent);
            if (!AllowlistedMacOsWorkflows.Contains(fileName) && MacOsRunnerPattern.IsMatch(stripped))
            {
                violations.Add(
                    $"{fileName}: references a macOS runner, but only ci.yml and mac-debug.yml may reference macOS runners.");
            }
        }

        var ci = list.FirstOrDefault(w => string.Equals(w.FileName, "ci.yml", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(ci.FileName))
            violations.Add("ci.yml: workflow file is missing.");
        else
            ValidateCiWorkflow(StripYamlComments(ci.Content), violations);

        var macDebug = list.FirstOrDefault(w => string.Equals(w.FileName, "mac-debug.yml", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(macDebug.FileName))
            violations.Add("mac-debug.yml: workflow file is missing.");
        else
            ValidateMacDebugWorkflow(StripYamlComments(macDebug.Content), violations);

        return violations;
    }

    private static void ValidateCiWorkflow(string strippedYaml, List<string> violations)
    {
        var onBlock = ExtractTopLevelSection(strippedYaml, "on");
        if (onBlock is null)
        {
            violations.Add("ci.yml: missing top-level 'on:' trigger section.");
            return;
        }

        var triggers = ParseTriggerNames(onBlock);
        if (triggers.Contains("push"))
            violations.Add("ci.yml: 'on:' must never contain 'push' (macOS cost guard).");

        var crons = ExtractScheduleCrons(onBlock);
        if (crons.Count > 1)
            violations.Add($"ci.yml: 'schedule:' must contain at most one cron entry, found {crons.Count}.");

        foreach (var cron in crons)
        {
            if (!IsAtMostOncePerDayCron(cron))
            {
                violations.Add(
                    $"ci.yml: schedule cron '{cron}' must run at most once per day with fixed minute and hour fields.");
            }
        }

        var lines = strippedYaml.Split('\n');
        var planRange = FindJobsPlanLineRange(lines);
        for (var i = 0; i < lines.Length; i++)
        {
            var inPlan = planRange is not null && i >= planRange.Value.Start && i < planRange.Value.End;
            var isPlanVarDef = inPlan && PlanMacOsVarDefPattern.IsMatch(lines[i]);
            if (!isPlanVarDef && MacOsRunnerPattern.IsMatch(lines[i]))
            {
                violations.Add(
                    $"ci.yml: line {i + 1} references a macOS runner outside 'jobs.plan' variable definitions.");
            }
        }

        var jobsBlock = ExtractTopLevelSection(strippedYaml, "jobs");
        var planBlock = jobsBlock is null ? null : ExtractChildSection(jobsBlock, "plan");
        if (planBlock is null)
        {
            violations.Add("ci.yml: missing 'jobs.plan' section.");
            return;
        }

        var caseMatch = CaseBlockPattern.Match(planBlock);
        if (!caseMatch.Success)
        {
            violations.Add("ci.yml: 'jobs.plan' must contain a 'case ... in ... esac' event dispatch.");
            return;
        }

        var planWithoutCase = string.Concat(
            planBlock.AsSpan(0, caseMatch.Index),
            planBlock.AsSpan(caseMatch.Index + caseMatch.Length));
        foreach (var planLine in planWithoutCase.Split('\n'))
        {
            if (!PlanMacOsVarDefPattern.IsMatch(planLine) && MacOsTokenPattern.IsMatch(planLine))
            {
                violations.Add(
                    "ci.yml: 'jobs.plan' must not reference macos or intel outside variable definitions and allowed 'case' arms.");
                break;
            }

            if (!PlanWindowsVarDefPattern.IsMatch(planLine) && WindowsTokenPattern.IsMatch(planLine))
            {
                violations.Add(
                    "ci.yml: 'jobs.plan' must not reference windows outside variable definitions and allowed 'case' arms.");
                break;
            }
        }

        var arms = CaseArmPattern.Matches(caseMatch.Groups[1].Value);
        if (arms.Count == 0)
        {
            violations.Add("ci.yml: 'jobs.plan' case block has no match arms.");
            return;
        }

        var hasDefaultArm = false;
        foreach (Match arm in arms)
        {
            var rawPattern = arm.Groups[1].Value.Trim();
            var body = arm.Groups[2].Value;
            var alternatives = rawPattern.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (alternatives.Contains("*", StringComparer.Ordinal))
                hasDefaultArm = true;

            var allowed = alternatives.Length > 0
                          && alternatives.All(a => a is "schedule" or "workflow_dispatch");
            if (!allowed && MacOsTokenPattern.IsMatch(body))
            {
                violations.Add(
                    $"ci.yml: 'jobs.plan' arm '{rawPattern})' must not include macos or intel runners.");
            }

            if (!allowed && WindowsTokenPattern.IsMatch(body))
            {
                violations.Add(
                    $"ci.yml: 'jobs.plan' arm '{rawPattern})' must not include windows runners.");
            }
        }

        if (!hasDefaultArm)
            violations.Add("ci.yml: 'jobs.plan' case block must keep an explicit '*)' default arm without macOS or Windows.");
    }

    private static void ValidateMacDebugWorkflow(string strippedYaml, List<string> violations)
    {
        var onBlock = ExtractTopLevelSection(strippedYaml, "on");
        if (onBlock is null)
        {
            violations.Add("mac-debug.yml: missing top-level 'on:' trigger section.");
            return;
        }

        var triggers = ParseTriggerNames(onBlock);
        if (triggers.Count != 1 || !triggers.Contains("workflow_dispatch"))
        {
            violations.Add(
                $"mac-debug.yml: 'on:' must contain only 'workflow_dispatch', found: [{string.Join(", ", triggers)}].");
        }
    }

    private static string StripYamlComments(string yaml)
    {
        var lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder(yaml.Length);
        foreach (var line in lines)
        {
            var inSingle = false;
            var inDouble = false;
            var cut = line.Length;
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                if (ch == '\'' && !inDouble)
                {
                    if (inSingle && i + 1 < line.Length && line[i + 1] == '\'')
                        i++;
                    else
                        inSingle = !inSingle;
                }
                else if (ch == '"' && !inSingle)
                {
                    if (inDouble && IsEscaped(line, i))
                        continue;
                    inDouble = !inDouble;
                }
                else if (ch == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                {
                    cut = i;
                    break;
                }
            }

            sb.Append(line, 0, cut).Append('\n');
        }

        return sb.ToString();
    }

    private static bool IsEscaped(string line, int index)
    {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && line[i] == '\\'; i--)
            backslashes++;
        return (backslashes & 1) == 1;
    }

    private static string? ExtractTopLevelSection(string yaml, string key)
    {
        var lines = yaml.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = TopLevelKeyPattern.Match(lines[i]);
            if (!match.Success || !string.Equals(match.Groups[1].Value, key, StringComparison.Ordinal))
                continue;

            var sb = new StringBuilder();
            var inline = match.Groups[2].Value.Trim();
            if (inline.Length > 0)
                sb.AppendLine(inline);

            for (var j = i + 1; j < lines.Length; j++)
            {
                var next = lines[j];
                if (string.IsNullOrWhiteSpace(next))
                {
                    sb.AppendLine();
                    continue;
                }

                if (!char.IsWhiteSpace(next[0]))
                    break;

                sb.AppendLine(next);
            }

            return sb.ToString();
        }

        return null;
    }

    private static string? ExtractChildSection(string parentBlock, string childKey)
    {
        var lines = parentBlock.Split('\n');
        int? childIndent = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var indent = CountLeadingSpaces(line);
            if (childIndent is null)
                childIndent = indent;

            if (indent != childIndent.Value)
                continue;

            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith(childKey + ":", StringComparison.Ordinal))
                continue;

            var sb = new StringBuilder();
            for (var j = i + 1; j < lines.Length; j++)
            {
                var next = lines[j];
                if (string.IsNullOrWhiteSpace(next))
                {
                    sb.AppendLine();
                    continue;
                }

                if (CountLeadingSpaces(next) <= indent)
                    break;

                sb.AppendLine(next);
            }

            return sb.ToString();
        }

        return null;
    }

    private static (int Start, int End)? FindJobsPlanLineRange(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var match = TopLevelKeyPattern.Match(lines[i]);
            if (!match.Success || !string.Equals(match.Groups[1].Value, "jobs", StringComparison.Ordinal))
                continue;

            var jobsEnd = lines.Length;
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (!string.IsNullOrWhiteSpace(lines[j]) && !char.IsWhiteSpace(lines[j][0]))
                {
                    jobsEnd = j;
                    break;
                }
            }

            int? childIndent = null;
            for (var j = i + 1; j < jobsEnd; j++)
            {
                var line = lines[j];
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                var indent = CountLeadingSpaces(line);
                childIndent ??= indent;
                if (indent != childIndent.Value)
                    continue;

                if (!line.TrimStart().StartsWith("plan:", StringComparison.Ordinal))
                    continue;

                var planEnd = jobsEnd;
                for (var k = j + 1; k < jobsEnd; k++)
                {
                    if (!string.IsNullOrWhiteSpace(lines[k]) && CountLeadingSpaces(lines[k]) <= indent)
                    {
                        planEnd = k;
                        break;
                    }
                }

                return (j, planEnd);
            }

            return null;
        }

        return null;
    }

    private static HashSet<string> ParseTriggerNames(string onBlock)
    {
        var triggers = new HashSet<string>(StringComparer.Ordinal);
        var trimmedBlock = onBlock.Trim();
        if (trimmedBlock.Length == 0)
            return triggers;

        // Handles inline and multiline flow lists such as `on: [push, pull_request]`.
        if (trimmedBlock.StartsWith('['))
        {
            var closeIndex = trimmedBlock.IndexOf(']');
            var flowContent = closeIndex >= 0 ? trimmedBlock[1..closeIndex] : trimmedBlock[1..];
            foreach (var item in flowContent.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var unquoted = item.Trim('\'', '"', ' ', '\t', '\r', '\n');
                if (unquoted.Length > 0)
                    triggers.Add(unquoted);
            }

            return triggers;
        }

        var lines = onBlock.Split('\n');
        int? keyIndent = null;

        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var indent = CountLeadingSpaces(raw);
            var trimmed = raw.Trim();
            if (keyIndent is null && indent == 0 && !trimmed.Contains(':', StringComparison.Ordinal))
            {
                triggers.Add(trimmed.Trim('\'', '"'));
                return triggers;
            }

            if (keyIndent is null)
                keyIndent = indent;

            if (indent != keyIndent.Value)
                continue;

            var colon = trimmed.IndexOf(':');
            if (colon > 0)
                triggers.Add(trimmed[..colon].Trim());
        }

        return triggers;
    }

    private static List<string> ExtractScheduleCrons(string onBlock)
    {
        var scheduleBlock = ExtractChildSection(onBlock, "schedule");
        if (scheduleBlock is null)
            return [];

        var crons = new List<string>();
        foreach (var line in scheduleBlock.Split('\n'))
        {
            var match = ScheduleCronPattern.Match(line);
            if (match.Success)
                crons.Add(match.Groups[1].Value.Trim());
        }

        return crons;
    }

    private static bool IsAtMostOncePerDayCron(string cron)
    {
        var fields = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
            return false;

        return FixedIntegerPattern.IsMatch(fields[0])
               && FixedIntegerPattern.IsMatch(fields[1])
               && int.TryParse(fields[0], out var minute) && minute is >= 0 and <= 59
               && int.TryParse(fields[1], out var hour) && hour is >= 0 and <= 23;
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
            count++;
        return count;
    }

    private static IEnumerable<(string FileName, string Content)> ValidBaselineWorkflows() =>
        [("ci.yml", ValidCiYaml()), ("mac-debug.yml", ValidMacDebugYaml())];

    private static string ValidCiYaml() => """
        name: CI
        on:
          pull_request:
          merge_group:
          schedule:
            - cron: '17 3 * * *'
          workflow_dispatch:
        jobs:
          plan:
            steps:
              - run: |
                  windows='{"os":"windows-latest","icu_rid":"win-x64"}'
                  macos='{"os":"macos-15","icu_rid":"osx-arm64"}'
                  intel='{"os":"macos-15-intel","icu_rid":"osx-x64"}'
                  case "$EVENT" in
                    merge_group) m="" ;;
                    workflow_dispatch) m="$windows,$macos,$intel" ;;
                    schedule) m="$windows,$macos" ;;
                    *) m="" ;;
                  esac
                  echo "matrix=[$m]" >> "$GITHUB_OUTPUT"
          build-and-test:
            needs: [plan]
            runs-on: ${{ needs.changes.outputs.code == 'false' && 'ubuntu-latest' || matrix.os }}
        """;

    private static string ValidMacDebugYaml() => """
        name: mac debug
        on:
          workflow_dispatch:
        jobs:
          mac-debug:
            runs-on: macos-15
        """;
}
