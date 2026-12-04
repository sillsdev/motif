using System.Runtime.CompilerServices;
using SIL.Motif.Commands.Queries;

namespace SIL.Motif.Tests.Commands;

internal static class ReadingIdentityTestInitializer
{
    // A grammar text starting with "feat-" is its own identity; every other stub has none.
#pragma warning disable CA2255 // The seam must be set before any test runs a query.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init() => ReadingIdentities.Open = path => new StubIdentity(File.ReadAllText(path) is var text && text.StartsWith("feat-", StringComparison.Ordinal) ? text : "");

    private sealed class StubIdentity(string text) : IReadingIdentity
    {
        public string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs) =>
            text.Length == 0 ? "" : "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(text + ":" + string.Join("+", morphs.Select(morph => morph.Form + "/" + morph.Msa)))));

        public void Dispose() { }
    }
}
