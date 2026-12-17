using System.Runtime.CompilerServices;
using SIL.Motif.Commands.Queries;

namespace SIL.Motif.Tests.Commands;

internal static class ReadingIdentityTestInitializer
{
    // A grammar text starting with "feat-" or "merge" is its own identity; every other stub has none.
#pragma warning disable CA2255 // The seam must be set before any test runs a query.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init() => ReadingIdentities.OpenHook.SetEverywhere(path => new StubIdentity(File.ReadAllText(path) is var text && (text.StartsWith("feat-", StringComparison.Ordinal) || text.StartsWith("merge", StringComparison.Ordinal)) ? text : ""));

    private sealed class StubIdentity(string text) : IReadingIdentity
    {
        // A grammar text starting with "merge" owns every allomorph through one entry, "merge-entry" through another.
        public string? EntryOf(string form) => text.StartsWith("merge", StringComparison.Ordinal) ? (text == "merge-entry" ? "entry-2" : "entry-1") : null;

        public string Identity(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs, SIL.Motif.Contract.Query.Readings.SignatureForm form) =>
            text.Length == 0 || text.StartsWith("merge", StringComparison.Ordinal) ? "" : "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(text + ":" + string.Join("+", morphs.Select(morph => (form == SIL.Motif.Contract.Query.Readings.SignatureForm.Morphs ? "" : morph.Form) + "/" + morph.Msa)))));

        public void Dispose() { }
    }
}
