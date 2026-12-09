using System.Text.RegularExpressions;
using SIL.Motif.Cli;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Every flag a verb's code reads is declared in that verb's usage lines. An undeclared flag is refused, so a read the
/// usage lines omit is a flag that worked and now fails. The scan is over the text of <c>Program.cs</c>, one top-level
/// <c>case "verb":</c> block at a time, against the flags of every usage line of that verb's family. A call to a shared
/// helper counts as reading the helper's flags (<see cref="CliHelperFlags"/>, or the helper's own file for the per-verb
/// argument readers), and a second test keeps each helper's reads inside its set.
/// </summary>
public sealed class FlagReadsAreDeclaredTests
{
    private static readonly string ProgramText = File.ReadAllText(Path.Combine(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..")), "src", "SIL.Motif.Cli", "Program.cs"));

    // The flag accessors: flags[...], GetValueOrDefault, ContainsKey, TryGetValue, Text, Number.
    private static readonly Regex Read = new(
        @"(?:\bflags\s*(?:\[|\.(?:GetValueOrDefault|ContainsKey|TryGetValue)\()|\b(?:Text|Number|ReadRepeatedFlagValues\(flags,)\s*\(?)\s*""([a-z][a-z0-9-]*)""",
        RegexOptions.Compiled);

    // A list of names read as a group: Malformed("a", "b"), `flag is not ("a" or "b")`.
    private static readonly Regex Group = new(@"(?:Malformed\(|\bflag is not \()([^)]*)\)", RegexOptions.Compiled);
    private static readonly Regex Quoted = new(@"""([a-z][a-z0-9-]*)""", RegexOptions.Compiled);

    // Flags the code sets itself or reads for another purpose; none is a command-line flag of its own.
    private static readonly string[] Internal = ["intent"];

    // Reads that reject a flag the verb deliberately does not take, so they declare nothing.
    private static readonly string[] Refusals = ["preflight reads --draft", "apply reads --user", "query reads --corpus"];

    // A shared helper call reads the helper's flags; the last test checks each set against its body.
    private static readonly (Regex Call, string[] Flags)[] HelperCalls =
    [
        (new(@"\bPagingFlags\.(?:Read|TryLimit|Page)\("), CliHelperFlags.Paging),
        (new(@"\bPagingFlags\.Paged\b"), CliHelperFlags.Paged),
        (new(@"\b(?:HasAnyLicenceFlag|CapabilitiesFromFlags)\("), CliHelperFlags.Licence),
        (new(@"\bTryReadCitation\("), CliHelperFlags.Citation),
        (new(@"\bTryReadSelectionLimits\("), CliHelperFlags.SelectionLimits),
    ];

    // The per-verb argument readers: a call into one reads every flag its file reads.
    private static readonly string[] ReaderFiles =
        ["TrialCli", "TrialSiblingsCli", "TrialCostCli", "SubjectQueryCli", "CorpusQueryCli", "EvidenceExportCli"];

    private static string CliSource(string name) => File.ReadAllText(Path.Combine(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..")), "src", "SIL.Motif.Cli", name + ".cs"));

    private static IEnumerable<string> HelperReads(string text) =>
        HelperCalls.Where(helper => helper.Call.IsMatch(text)).SelectMany(helper => helper.Flags)
            .Concat(ReaderFiles.Where(file => text.Contains(file + ".", StringComparison.Ordinal)).SelectMany(file => FlagsRead(CliSource(file))));

    private static IEnumerable<string> FlagsRead(string text) =>
        Read.Matches(text).Select(match => match.Groups[1].Value)
            .Concat(Group.Matches(text).SelectMany(match => Quoted.Matches(match.Groups[1].Value).Select(name => name.Groups[1].Value)))
            .Except(Internal).Distinct(StringComparer.Ordinal);

    /// <summary>The text of each top-level <c>case "verb":</c> block, keyed by the verb.</summary>
    private static IEnumerable<(string Verb, string Text)> VerbBlocks()
    {
        var starts = Regex.Matches(ProgramText, @"^        case ""([a-z][a-z0-9-]*)""(?: when [^\n]*)?:\r?$", RegexOptions.Multiline).ToList();
        for (var index = 0; index < starts.Count; index++)
        {
            // The last block ends at the switch's default, before the helpers that follow it.
            var end = index + 1 < starts.Count ? starts[index + 1].Index
                : ProgramText.IndexOf("\n        default:", starts[index].Index, StringComparison.Ordinal);
            yield return (starts[index].Groups[1].Value, ProgramText[starts[index].Index..end]);
        }
    }

    private static string Between(string startMarker, string endMarker)
    {
        var start = ProgramText.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, startMarker);
        return ProgramText[start..ProgramText.IndexOf(endMarker, start, StringComparison.Ordinal)];
    }

    private static IEnumerable<string> Missing(string family, IEnumerable<string> read)
    {
        var known = CliFlagCheck.KnownFlags(family);
        return known is null ? [] : read.Where(flag => !known.Contains(flag, StringComparer.Ordinal));
    }

    [Fact]
    public void EveryFlagAVerbBlockReadsIsDeclaredInItsUsageLines()
    {
        var checkedVerbs = 0;
        var undeclared = new List<string>();
        foreach (var group in VerbBlocks().GroupBy(block => block.Verb))
        {
            // A verb's subverbs form separate families; a flag any of them declares counts.
            var families = CliFlagCheck.FamiliesStartingWith(group.Key).ToList();
            if (families.Count == 0) continue;
            checkedVerbs++;
            var known = families.SelectMany(family => CliFlagCheck.KnownFlags(family)!).ToHashSet(StringComparer.Ordinal);
            undeclared.AddRange(group.SelectMany(block => FlagsRead(block.Text).Concat(HelperReads(block.Text))).Distinct()
                .Where(flag => !known.Contains(flag)).Select(flag => $"{group.Key} reads --{flag}")
                .Where(read => !Refusals.Contains(read)));
        }

        Assert.True(checkedVerbs >= 40, $"The scan matched only {checkedVerbs} verbs: the case-block pattern no longer fits Program.cs.");
        Assert.True(undeclared.Count == 0, "Read in code, declared in no usage line: " + string.Join("; ", undeclared));
    }

    [Fact]
    public void TheSharedHelpersReadOnlyDeclaredFlags()
    {
        var stage = FlagsRead(Between("CommandResult StageSource<", "\n    }\n")).ToList();
        var attribution = FlagsRead(Between("static ApplyAttribution ApplyAttributionFromFlags(", "\n}\n")).ToList();

        Assert.Contains("effects", stage);
        Assert.Contains("message", attribution);
        // StageSource serves every source verb that takes --apply; the attribution reads also serve apply.
        var gaps = new List<string>();
        foreach (var family in CliFlagCheck.FamiliesStartingWith("source").Where(family => family != "source"))
        {
            // Only the staging verbs take --apply; `source list` and the like do not.
            if (CliFlagCheck.KnownFlags(family)!.Contains("apply"))
                gaps.AddRange(Missing(family, stage.Concat(attribution)).Select(flag => $"{family} reads --{flag}"));
        }
        gaps.AddRange(Missing("apply", attribution).Select(flag => $"apply reads --{flag}"));
        Assert.True(gaps.Count == 0, "Read in a shared helper, declared in no usage line: " + string.Join("; ", gaps));
    }

    [Fact]
    public void EveryPagedCallsCommandDeclaresTheWholePagedSet()
    {
        // Paged names its command as a string argument, so the check is per command, not per verb block.
        var calls = Regex.Matches(ProgramText, @"PagingFlags\.Paged\([^""]*""([a-z][a-z -]*)""").Select(match => match.Groups[1].Value).ToList();
        Assert.True(calls.Count >= 3, "No PagingFlags.Paged calls found: the pattern no longer fits Program.cs.");
        var gaps = calls.SelectMany(command => Missing(command, CliHelperFlags.Paged).Select(flag => $"{command} pages with --{flag}")).ToList();
        Assert.True(gaps.Count == 0, "Declare in the usage line: " + string.Join("; ", gaps));
    }

    [Fact]
    public void EachSharedHelperReadsOnlyItsDeclaredFlagSet()
    {
        var corpusCommands = File.ReadAllText(Path.Combine(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..")), "src", "SIL.Motif.Commands", "CorpusCommands.cs"));
        var capabilities = corpusCommands[corpusCommands.IndexOf("CapabilitiesFromFlags(", StringComparison.Ordinal)..];
        capabilities = capabilities[..capabilities.IndexOf("static bool? Tri", StringComparison.Ordinal)];
        var checks = new (string Helper, IEnumerable<string> Reads, string[] Set)[]
        {
            ("PagingFlags", FlagsRead(CliSource("PagingFlags")), CliHelperFlags.Paged),
            ("HasAnyLicenceFlag", FlagsRead(Between("static bool HasAnyLicenceFlag(", ";\n")), CliHelperFlags.Licence),
            ("CapabilitiesFromFlags", FlagsRead(capabilities).Concat(Quoted.Matches(capabilities).Select(m => m.Groups[1].Value)
                .Where(name => name.StartsWith("may-", StringComparison.Ordinal) || name is "requires-attribution" or "licence-basis")), CliHelperFlags.Licence),
            ("TryReadCitation", FlagsRead(Between("static bool TryReadCitation(", "\n}\n")), CliHelperFlags.Citation),
            ("TryReadSelectionLimits", FlagsRead(Between("static bool TryReadSelectionLimits(", "\n}\n")), CliHelperFlags.SelectionLimits),
        };
        var strays = checks.SelectMany(check => check.Reads.Except(check.Set).Select(flag => $"{check.Helper} reads --{flag}")).ToList();
        Assert.True(strays.Count == 0, "A helper reads a flag outside its set: " + string.Join("; ", strays));
    }
}
