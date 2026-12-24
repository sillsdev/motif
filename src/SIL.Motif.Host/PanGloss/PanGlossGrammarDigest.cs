using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Reads a project file's whole grammar digest from PanGloss through an admitted invocation. Returns null when the
/// parser cannot name the whole grammar under the current semantics rule or returns a malformed digest.
/// </summary>
public static partial class PanGlossGrammarDigest
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Whether <paramref name="value"/> is a lowercase SHA-256 grammar digest (<c>sha256:</c> + 64 hex chars).</summary>
    public static bool IsDigest(string? value) => value is not null && DigestPattern().IsMatch(value);

    /// <summary>Reads the whole grammar digest of <paramref name="sourcePath"/> asynchronously.</summary>
    public static async Task<string?> ReadAsync(string parserPath, string sourcePath,
        string label = "grammar-digest", CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(parserPath) || string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            return null;
        var outcome = await new PanGlossInvoker(parserPath).RunAsync(
            new PanGlossRequest.ImportDigest(sourcePath), label, cancellationToken, timeout ?? DefaultTimeout)
            .ConfigureAwait(false);
        if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (outcome is not PanGlossOutcome.Completed completed) return null;
        try
        {
            using var document = JsonDocument.Parse(completed.Output);
            var root = document.RootElement;
            if (root.GetProperty("grammarDigestSemantics").GetString() != PanGlossInterfaceVersions.GrammarDigestSemantics ||
                root.GetProperty("complete").ValueKind != JsonValueKind.True)
                return null;
            var digest = root.GetProperty("grammarDigest").GetString();
            return IsDigest(digest) ? digest : null;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Reads the whole grammar digest of <paramref name="sourcePath"/> synchronously.</summary>
    public static string? Read(string parserPath, string sourcePath,
        string label = "grammar-digest", CancellationToken cancellationToken = default, TimeSpan? timeout = null) =>
        ReadAsync(parserPath, sourcePath, label, cancellationToken, timeout).GetAwaiter().GetResult();

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    private static partial Regex DigestPattern();
}
