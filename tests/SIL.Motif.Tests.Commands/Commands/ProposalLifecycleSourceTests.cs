using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A Proposal's status names and the table of which status may move to which live in one lifecycle
/// module, so a command or the store spelling a status itself would drift from that table unnoticed.
/// </summary>
public sealed class ProposalLifecycleSourceTests
{
    private static readonly Regex StatusLiteral = new(
        "\"(withdrawn|applied|rejected|deferred|superseded|proposed)\"", RegexOptions.None);

    // Files whose matching literal is not a Proposal status, each with the reason.
    private static readonly Dictionary<string, string> NotAStatus = new(StringComparer.Ordinal)
    {
        ["SIL.Motif.Commands/Queries/TraceReadingBuilder.cs"] = "a parser trace step's outcome word",
        ["SIL.Motif.Host/Parsimony/MeasureRunner.cs"] = "a parser's effect on a Parsimony measure",
        ["SIL.Motif.Host/Parsimony/ParsimonyViewsQuery.cs"] = "a Parsimony judgment state",
        ["SIL.Motif.Host/Parsimony/ParsimonyDispositionQuery.cs"] = "a Parsimony judgment state",
        ["SIL.Motif.Worker.Runtime/Store/HypothesisRepository.cs"] = "a hypothesis ledger status, not a Proposal's",
        ["SIL.Motif.Contract/Responses/ProjectStanding.cs"] = "a form's standing in the project, not a Proposal's",
        ["SIL.Motif.Contract/Query/QuerySources.cs"] = "the applied-count column name of the objects query source",
        ["SIL.Motif.Commands/Queries/WhyNotProjection.cs"] = "the parser's result words in a why-not report",
        ["SIL.Motif.Commands/Queries/WhyNotTraceStops.cs"] = "the parser's result words in a why-not report",
        ["SIL.Motif.Commands/Queries/RejectionTraceProjection.cs"] = "the parser's path outcome words in a rejection trace",
        ["SIL.Motif.Commands/Queries/RejectionTraceSentences.cs"] = "the parser's event reason words in a rejection trace",
        ["SIL.Motif.Commands/Queries/FormsQueryCommand.cs"] = "the applied-count column of the objects query source",
        ["SIL.Motif.Contract/Query/SavedQueries.cs"] = "the applied-count column of a saved objects query",
        ["SIL.Motif.Contract/Query/Subjects/ReadSubjects.cs"] = "the applied-count column of the objects and uses subjects",
        ["SIL.Motif.Commands/Queries/Subjects/SubjectRunner.cs"] = "the applied-count column of a subject read",
        ["SIL.Motif.Commands/Lexicon/LexiconDocumentReader.cs"] = "a PanGloss lexicon entry's state word",
        ["SIL.Motif.Commands/Lexicon/LexiconDocumentImport.cs"] = "a PanGloss lexicon entry's state word",
        ["SIL.Motif.Commands/Queries/Subjects/EntryOrigins.cs"] = "the applied-time key of the origin column",
        ["SIL.Motif.Commands/Queries/Subjects/GrammarObjectSubjectReaders.cs"] = "the applied-count column of the objects and uses subjects",
    };

    [Fact]
    public void NoProposalStatusLiteralOutsideTheLifecycle()
    {
        var src = Path.Combine(RepoPaths.FindRepoRoot(), "src");
        var offences = new List<string>();
        foreach (var project in new[] { "SIL.Motif.Commands", "SIL.Motif.Worker.Runtime", "SIL.Motif.Host", "SIL.Motif.Contract" })
        foreach (var file in Directory.EnumerateFiles(Path.Combine(src, project), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (relative.EndsWith("/ProposalLifecycle.cs", StringComparison.Ordinal) || NotAStatus.ContainsKey(relative))
                continue;
            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                var code = line.TrimStart();
                if (code.StartsWith("//", StringComparison.Ordinal)) continue;
                if (StatusLiteral.IsMatch(line)) offences.Add($"{relative}:{number}: {code}");
            }
        }

        Assert.True(offences.Count == 0, string.Join(Environment.NewLine, offences));
    }
}
