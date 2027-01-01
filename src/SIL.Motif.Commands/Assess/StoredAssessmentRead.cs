using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

/// <summary>Reads the word rows of a stored Assessment, a page or a whole file, and never starts a parse.</summary>
public static class StoredAssessmentRead
{
    /// <summary>The query a stored page's cursor is bound to: the Assessment, not the words once measured.</summary>
    public static string CursorKey(string assessmentId) =>
        PageCursorBinding.KeyOf("assessment", [KeyValuePair.Create("assessment", assessmentId)]);

    /// <summary>
    /// The page of <paramref name="assessmentId"/> at <paramref name="offset"/>. With <paramref name="outPath"/> the rows go
    /// to that file instead, every row from the offset unless <paramref name="limit"/> is given, and the answer is the
    /// page without its rows beside the file's receipt.
    /// </summary>
    public static CommandOutcome<JsonObject> Read(string fwDataPath, string assessmentId, int offset, int? limit,
        bool detailed, string? outPath, bool force, Actor? actor)
    {
        if (outPath is not null) ArgumentNullException.ThrowIfNull(actor);
        var absent = CommandOutcome<JsonObject>.Refused(Missing(assessmentId));
        return ProjectStoreCommand.ReadExisting(fwDataPath, absent, (database, _) =>
        {
            AssessmentRecord record;
            try { record = new AssessmentRepository(database).Get(assessmentId); }
            catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException) { return absent; }
            if (record.Words is null) return absent;
            using var bound = PageCursorBinding.Also(CursorKey(assessmentId));
            if (outPath is null)
            {
                var page = AssessSummary.PageStored(assessmentId, record.Words, offset, limit, detailed);
                if (record.Invocation is { } invocation) page["invocation"] = invocation.InvocationId;
                return CommandOutcome<JsonObject>.Success(page);
            }
            var (header, rows, count) = AssessSummary.StoredRows(assessmentId, record.Words, offset, limit, detailed);
            var (receipt, refusal) = OutFileGuard.WriteJsonRows(outPath, force, header, "words", rows, count, fwDataPath, actor!);
            if (refusal is not null) return CommandOutcome<JsonObject>.Refused(refusal);
            header["out"] = ProjectionJson.ToNode(receipt);
            return CommandOutcome<JsonObject>.Success(header);
        });
    }

    private static Refusal Missing(string assessmentId) => new(
        RefusalCodes.AssessAssessmentNotFound, FailureReason.NotFound,
        $"There is no Assessment of words '{assessmentId}' in this project. Use an id an assess run or motif overview returned.",
        new Dictionary<string, string> { ["assessmentId"] = assessmentId });
}
