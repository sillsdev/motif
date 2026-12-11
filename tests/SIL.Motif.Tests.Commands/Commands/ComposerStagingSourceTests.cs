using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Every path that stages operations records a composer Apply can name; one that records a name with no verb reads as
/// "unknown" on every applied Proposal it makes (#1543).
/// </summary>
public sealed class ComposerStagingSourceTests
{
    // Steps that stage no operation, so they record no composer.
    private static readonly HashSet<string> StagesNothing = new(StringComparer.Ordinal) { "Validate", "Check record" };

    private static readonly Regex Recorded = new(
        "new(?: ComposeStep)?\\((?:null|\\w+), \"(\\w+)\"|ComposeIntoDraft\\([^;]*?, \"(\\w+)\"|ComposeJudgment\\([^;]*?, \"(\\w+)\"|RecordStagingComposer\\(draft, \"(\\w+)\"",
        RegexOptions.Singleline);

    [Fact]
    public void EveryComposerNameAStagingPathRecordsHasACatalogVerb()
    {
        var offences = new List<string>();
        var seen = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoPaths.FindRepoRoot(), "src", "SIL.Motif.Commands"), "ProposalCommands*.cs", SearchOption.AllDirectories)
                     .Concat(Directory.EnumerateFiles(Path.Combine(RepoPaths.FindRepoRoot(), "src", "SIL.Motif.Commands", "Lexicon"), "*.cs")))
            foreach (Match match in Recorded.Matches(File.ReadAllText(file)))
            {
                var name = match.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value;
                if (StagesNothing.Contains(name)) continue;
                seen++;
                if (ComposerVerbNames.Of(name) is not { } verb || !ComposerVerbNames.InCatalog(verb))
                    offences.Add($"{Path.GetFileName(file)}: {name}");
            }
        Assert.True(seen > 10, "the scan found no staging paths, so it no longer guards anything");
        Assert.True(offences.Count == 0, "Composer names with no catalog verb:\n" + string.Join('\n', offences));
    }

    [Fact]
    public void EveryDirectlyStagedVerbIsInTheStagingTable()
    {
        foreach (var composer in new[] { ComposerVerbNames.AddSetGlossComposer, ComposerVerbNames.AddDeleteLexemeFormComposer, ComposerVerbNames.PromoteGlossComposer, "AnalysisChange" })
            Assert.True(ComposerVerbNames.Of(composer) is { } verb && ComposerVerbNames.InCatalog(verb), composer);
    }
}
