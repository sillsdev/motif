using System.Globalization;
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
    internal static ParseInputs? TryRead(string executable, PanGlossRequest.Batch batch)
    {
        try
        {
            var source = batch.ImportedSnapshot is { } snapshot
                ? BatchInvocationEvidence.DigestFile(snapshot.Path)
                : PanGlossInvoker.SourceDigest(batch.ProjectFilePath);
            return Of(source, BatchInvocationEvidence.DigestFile(executable), batch);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A file-name-safe digest of every fact.</summary>
    internal string Key => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        SourceSha256, ExecutableSha256, WorkLimit.ToArgument(),
        PerWordLimitMs?.ToString(CultureInfo.InvariantCulture) ?? "none", MorphSpans ? "spans" : "plain"))));
}
