using SIL.Motif.Host.Platform;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SIL.Motif.RecordStore;

public sealed class ResourceContentStore(string storePath)
{
    private readonly string root = RecordStore.ResolvePath(storePath) + ".resources";

    public string Put(byte[] bytes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, hash);
        // A leftover blob that fails verification is rewritten from the correct bytes.
        if (!File.Exists(target) || !Verifies(target, hash))
        {
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                // The bytes reach the disk before the name appears, so a published reference never meets a torn file.
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes);
                    file.Flush(flushToDisk: true);
                }
                try { File.Move(temporary, target, overwrite: true); }
                catch (IOException) when (Verifies(target, hash)) { }
                NativeFiles.SyncDirectory(root); // the new name must survive a power cut too
            }
            finally { File.Delete(temporary); }
        }
        Read(hash);
        return hash;
    }

    private static bool Verifies(string target, string hash)
    {
        try { return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(target))) == hash; }
        catch (IOException) { return false; }
    }

    public byte[] Read(string hash)
    {
        if (hash.Length != 64 || hash.Any(c => !"0123456789abcdef".Contains(c)))
            throw new InvalidDataException("Invalid resource content hash.");
        var bytes = File.ReadAllBytes(Path.Combine(root, hash));
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
            throw new InvalidDataException("Project resource content hash mismatch: " + hash);
        return bytes;
    }
}
