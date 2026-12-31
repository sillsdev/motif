namespace SIL.Motif.Host.Store;

/// <summary>
/// A Motif store was made by another version of Motif, older or newer. Before 1.0 a stored shape is either
/// the current one or a version this build cannot use.
/// </summary>
/// <remarks>
/// It stays a <see cref="NotSupportedException"/> so every caller that already treats an unsupported store
/// as a refusal keeps doing so. <see cref="StorePath"/> is what the specific type adds: the file whose
/// version Motif refused; Motif never deletes it, and a backup taken before the change comes back with
/// <c>motif store restore</c>.
/// </remarks>
public sealed class MotifStoreVersionException : NotSupportedException
{
    public MotifStoreVersionException(string storePath, string message) : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        StorePath = storePath;
    }

    /// <summary>The fully resolved path of the refused store file.</summary>
    public string StorePath { get; }

    /// <summary>True when the store is older and a normal open would upgrade it, so deleting it is never the advice.</summary>
    public bool Upgradable { get; init; }

    /// <summary>True when a newer Motif made the store, so neither an upgrade nor a reset is offered: install the newer Motif or restore a pre-upgrade backup.</summary>
    public bool Newer { get; init; }

    /// <summary>What the upgrade would delete, when it was refused because nobody asked for that; otherwise null.</summary>
    public SavedResultCounts? WouldDelete { get; init; }

    /// <summary>The schema of the refused store, set with <see cref="WouldDelete"/>.</summary>
    public int FromSchema { get; init; }
}
