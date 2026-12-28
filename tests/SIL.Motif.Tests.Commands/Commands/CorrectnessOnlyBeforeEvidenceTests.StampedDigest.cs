using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed partial class CorrectnessOnlyBeforeEvidenceTests
{
    [Fact]
    public async Task ARunStampedWithADigestThatListsEveryWordIsStillBoundAndReused()
    {
        var parser = NewParser();
        var (path, pending, _) = await RunTriedProposalAsync(ListedWord, parser, ["Coverage", "Correctness"],
            UnlistedWord);
        var listed = TrialRuns(path, pending).Single(run => run.Selection.Words.Contains(ListedWord));
        // The form that also lists a wordform with no approved reading, spelled out for the one listed word.
        var listsEveryWord = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "[{\"Word\":\"" + ListedWord + "\",\"Analyses\":[]}]")));
        Assert.NotEqual(listsEveryWord, listed.Invocation!.ApprovedExpectationsSha256);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = replace(EvidenceJson, $old, $new) " +
                "WHERE InvocationId = $id;";
            command.Parameters.AddWithValue("$old", listed.Invocation.ApprovedExpectationsSha256!);
            command.Parameters.AddWithValue("$new", listsEveryWord);
            command.Parameters.AddWithValue("$id", listed.Invocation.InvocationId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var evidence = await ApplyAsync(path, pending, parser);

        Assert.True(evidence.Bound, evidence.Reason);
        Assert.Null(evidence.Unbound);
        Assert.Equal(2, evidence.Words);
        var (reused, parsed) = AssessBeforeAgain(path, parser, evidence);
        Assert.Empty(parsed);
        Assert.Equal(new ParseReuseReport(2, 0, null), reused);
    }
}
