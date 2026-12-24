using SIL.Motif.Host;

namespace SIL.Motif.Host.Baselines;

/// <summary>
/// Recognises the project files Motif writes once and never again, each in a folder named for its content's digest
/// inside its store. Only such a file may be read through a hard link in place of a copy.
/// </summary>
internal static class ImmutableSources
{
    /// <summary>Whether <paramref name="fwDataPath"/> is <c>baselines/&lt;digest&gt;/&lt;name&gt;.fwdata</c>.</summary>
    internal static bool IsPublishedBaseline(string fwDataPath) =>
        StoreOf(fwDataPath, MotifDataPaths.BaselinesFolder) is not null;

    // The store folder itself, or null when the file is not an entry of a store of that name.
    private static string? StoreOf(string fwDataPath, string storeName)
    {
        var entry = Path.GetDirectoryName(MachineScope.FullPath(fwDataPath));
        var store = Path.GetDirectoryName(entry);
        var digest = Path.GetFileName(entry);
        return store is not null && digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit) &&
            string.Equals(Path.GetFileName(store), storeName, StringComparison.OrdinalIgnoreCase)
                ? store : null;
    }
}
