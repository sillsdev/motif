using System.ComponentModel;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Projects;

/// <summary>
/// Names the physical file behind a path: device and inode on Linux and macOS, volume serial and file index on
/// Windows, plus the file system's own birth time where it reports one. A freed inode number is handed out again to the
/// next file created, so a store deleted and recreated while nothing held the old file open can come back with the
/// same device and inode; the birth time then tells the two files apart. The birth time is only compared when both
/// sides have a real one, so a file system without it never reports a false replacement. Where the file system keeps
/// no birth time either (tmpfs, 9p, some network shares), the store id written in the database tells two stores at
/// one inode apart; it is compared only when both sides read one.
/// </summary>
internal readonly record struct StoreFileIdentity(ulong Volume, ulong File, long CreatedTicks, long BirthTicks = 0,
    string? StoreId = null, ulong FileHigh = 0)
{
    /// <summary>Reads the identity of the file at a path, or null when it does not exist. Reading the store id costs a short database open.</summary>
    public static StoreFileIdentity? Read(string path, bool readStoreId = true)
    {
        if (!System.IO.File.Exists(path)) return null;
        var created = System.IO.File.GetCreationTimeUtc(path).Ticks;
        var storeId = readStoreId ? Host.Store.MotifDatabase.TryReadStoreId(path) : null;
        try
        {
            if (FileIdentity.Read(path) is not { } physical) return new StoreFileIdentity(0, 0, created, StoreId: storeId);
            return new StoreFileIdentity(physical.Volume, physical.Index, created, physical.BirthTicks, storeId, physical.IndexHigh);
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or IOException or
            Win32Exception or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException)
        {
            return new StoreFileIdentity(0, 0, created, StoreId: storeId);
        }
    }

    /// <summary>Whether the file now at a path is not the one this identity was read from.</summary>
    public bool IsReplacedBy(StoreFileIdentity? current) => current is not { } now ||
        (StoreId is not null && now.StoreId is not null && now.StoreId != StoreId) ||
        (File != 0 && now.File != 0
            ? now.Volume != Volume || now.File != File || now.FileHigh != FileHigh || (BirthTicks != 0 && now.BirthTicks != 0 && now.BirthTicks != BirthTicks)
            : now.CreatedTicks != CreatedTicks);
}
