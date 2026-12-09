using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands.Answers;

/// <summary>Reads a file of Answers: one per line, tab separated as kind (change or group), id, decision, rationale.</summary>
internal static class AnswerTsv
{
    internal static IReadOnlyList<AnswerIntent> Parse(string text)
    {
        var intents = new List<AnswerIntent>();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cells = line.Split('\t');
            if (cells.Length is < 3 or > 4 || cells[0] is not ("change" or "group") || cells[1].Length == 0)
                throw new ContractParseException(
                    $"Line {number}: expected 'change' or 'group', an id, a decision and an optional rationale, separated by tabs.");
            var promote = cells[2] == AnswerRecord.Promote;
            if (!promote && !AnswerDecisions.All.Contains(cells[2]))
                throw new ContractParseException($"Line {number}: the decision must be {string.Join(", ", AnswerDecisions.All)} or promote.");
            var rationale = cells.Length == 4 && cells[3].Length > 0 ? cells[3] : null;
            intents.Add(new(promote ? null : cells[2], cells[0] == "change" ? cells[1] : null, cells[0] == "group" ? cells[1] : null,
                rationale, promote));
        }
        return intents.Count > 0 ? intents : throw new ContractParseException("The file holds no Answers.");
    }
}
