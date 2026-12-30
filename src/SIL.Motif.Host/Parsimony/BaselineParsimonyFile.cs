using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Parsimony;

/// <summary>
/// The summary of one Baseline, kept as a small derived file in the Baseline's own folder, so it goes when the
/// Baseline does. A file that cannot be read, or was made by another parser or set of checks, counts as missing.
/// </summary>
public static class BaselineParsimonyFile
{
    /// <summary>The file's name beside the Baseline's <c>.fwdata</c>.</summary>
    public const string FileName = "parsimony-summary.json";

    private sealed record Stored(string Key, ParsimonySummary Summary);

    private static readonly JsonSerializerOptions Options = MotifJson.CreateOptions();

    /// <summary>The kept summary for this Baseline and parser, or null.</summary>
    public static ParsimonySummary? Read(string fwDataPath, BaselineToken token, string parserPath)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(PathBeside(fwDataPath)), Options);
            return stored?.Key == Key(token, parserPath) ? stored.Summary : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The kept summary, or a new one that is then kept. A file that cannot be written costs only the next run.
    /// </summary>
    public static async Task<ParsimonySummaryResult> ReadOrRunAsync(IPanGlossInvoker invoker, string parserPath,
        ParsimonySummaryRequest request, CancellationToken cancellationToken = default)
    {
        using var lease = AssessmentRunLock.AcquireForBaseline(request.FwDataPath, cancellationToken);
        if (Read(request.FwDataPath, request.BaselineToken, parserPath) is { } kept)
            return new ParsimonySummaryResult(kept, null);
        var result = await ParsimonySummaryRunner.RunAsync(invoker,
            request.ParserPath is null ? request with { ParserPath = parserPath } : request,
            cancellationToken).ConfigureAwait(false);
        if (result.Summary is { } summary)
        {
            try
            {
                File.WriteAllBytes(PathBeside(request.FwDataPath), JsonSerializer.SerializeToUtf8Bytes(
                    new Stored(Key(request.BaselineToken, parserPath), summary), Options));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    private static string PathBeside(string fwDataPath) =>
        Path.Combine(Path.GetDirectoryName(fwDataPath)!, FileName);

    private static string Key(BaselineToken token, string parserPath) => string.Join('|', token.BundleDigest,
        ParserIdentity.KeyOf(parserPath), MeasureCatalog.MeasureSetVersion,
        PanGlossInterfaceVersions.FactsSchemaVersion, EvidenceSchema.Version);
}
