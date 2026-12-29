using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Rendering;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>show marks the operations of an Answer and no others, in JSON and in text.</summary>
public sealed class ProposalShowAnswerMarkTests
{
    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ProposalDetailProjection Mixed(out string[] answerIds)
    {
        var marker = JsonSerializer.SerializeToElement(new { answer = new { change = "c1", by = "person", correction = false } });
        var grammar = new OperationEnvelope(CanonicalId.Parse(Id(1)), "lexical/lexEntry/setHeadword", target: CanonicalId.Parse(Id(10)));
        var record = new OperationEnvelope(CanonicalId.Parse(Id(2)), AnswerOperations.RecordKind, target: CanonicalId.Parse(Id(11)), extensions: marker);
        var evaluation = new OperationEnvelope(CanonicalId.Parse(Id(3)), "analysis/wfiAnalysis/addRefEvaluations", target: CanonicalId.Parse(Id(12)), extensions: marker);
        var sibling = new OperationEnvelope(CanonicalId.Parse(Id(4)), "analysis/wfiAnalysis/addRefEvaluations", target: CanonicalId.Parse(Id(13)),
            extensions: JsonSerializer.SerializeToElement(new { changeId = "c2" }));
        answerIds = [Id(2), Id(3)];
        return new ProposalDetailProjection("p1", "Draft", null, null, null,
            [.. new[] { grammar, record, evaluation, sibling }.Select(ProposalOperationView.From)]);
    }

    [Fact]
    public void JsonMarksExactlyTheAnswerOperationsAndLeavesTheMemberOutOfTheOthers()
    {
        var detail = Mixed(out var answerIds);

        using var json = JsonDocument.Parse(ProjectionJson.Serialize(detail));

        foreach (var operation in json.RootElement.GetProperty("operations").EnumerateArray())
        {
            var id = operation.GetProperty("operationId").GetString()!;
            if (answerIds.Contains(id)) Assert.True(operation.GetProperty("answer").GetBoolean(), id);
            else Assert.False(operation.TryGetProperty("answer", out _), id);
        }
    }

    [Fact]
    public void TextMarksExactlyTheAnswerOperations()
    {
        var detail = Mixed(out var answerIds);

        var text = ProjectionTextRenderer.Render(detail);

        Assert.Equal(answerIds.Length, text.Split('\n').Count(line => line.Trim() == "answer:    true"));
        foreach (var id in answerIds)
        {
            var at = text.IndexOf(id + "  (", StringComparison.Ordinal);
            Assert.StartsWith("      answer:    true", text[(text.IndexOf('\n', at) + 1)..], StringComparison.Ordinal);
        }
    }
}
