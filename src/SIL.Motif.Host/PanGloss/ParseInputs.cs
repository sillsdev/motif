using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// The facts that can change a batch's rows: what was read, what read it and the limits that stop a word. Rows made
/// under equal facts may be joined into one result.
/// </summary>
internal sealed record ParseInputs(string SourceSha256, string ExecutableSha256, ParserWorkLimit WorkLimit,
    int? PerWordLimitMs, bool MorphSpans)
{
    internal static ParseInputs Of(string sourceSha256, string executableSha256, PanGlossRequest.Batch batch) =>
        new(sourceSha256, executableSha256, batch.PerWordParserWorkLimit ?? ParserWorkLimit.Default,
            batch.PerWordLimit is { } limit ? (int)limit.TotalMilliseconds : null, batch.CollectMorphSpans);

    /// <summary>Hashes what <paramref name="batch"/> reads and runs now, or null when either cannot be read.</summary>
    internal static ParseInputs? TryRead(string executable, PanGlossRequest.Batch batch, bool refused)
    {
        try
        {
            var source = batch.ImportedSnapshot is { } snapshot
                ? BatchInvocationEvidence.DigestFile(snapshot.Path)
                : PanGlossInvoker.SourceDigest(batch.ProjectFilePath);
            return Of(source, ListedStemGuesses.ParserKeyOfFile(executable, refused), batch);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The name rows are kept under between runs.</summary>
    // No time limit, unlike equality: an estimate moves between runs, and time-stopped rows are not reused.
    internal string Key => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        SourceSha256, ExecutableSha256, WorkLimit.ToArgument(), MorphSpans ? "spans" : "plain"))));
}
