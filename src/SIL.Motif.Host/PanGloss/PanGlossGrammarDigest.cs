using System.Text.Json;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Reads a project file's whole grammar digest from PanGloss without taking a parser slot. Returns null when the parser
/// cannot name the whole grammar under the current semantics rule.
/// </summary>
public static class PanGlossGrammarDigest
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Reads the whole grammar digest of <paramref name="sourcePath"/> asynchronously.</summary>
    public static async Task<string?> ReadAsync(string parserPath, string sourcePath,
        string label = "grammar-digest", CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(parserPath) || string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            return null;
        var outcome = await PanGlossInvoker.RunUnadmittedAsync(parserPath, new PanGlossRequest.ImportDigest(sourcePath),
            label, cancellationToken, timeout ?? DefaultTimeout).ConfigureAwait(false);
        if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (outcome is not PanGlossOutcome.Completed completed) return null;
        try
        {
            using var document = JsonDocument.Parse(completed.Output);
            var root = document.RootElement;
            if (root.GetProperty("grammarDigestSemantics").GetString() != PanGlossInterfaceVersions.GrammarDigestSemantics ||
                root.GetProperty("complete").ValueKind != JsonValueKind.True)
                return null;
            return root.GetProperty("grammarDigest").GetString();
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
}
