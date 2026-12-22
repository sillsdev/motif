using SIL.Motif.Host;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SIL.Motif.Host.Platform;

/// <summary>
/// Names the physical file behind a path or an open handle, the one reader of it: device and inode on Linux and macOS,
/// volume and file id on Windows, with the link count and the birth time where the file system reports them. Two paths
/// that name one file give equal identities. <c>BirthTicks</c> is a FILETIME count since 1601 on Windows and
/// <see cref="DateTime"/> ticks elsewhere, so compare it only between identities read on one OS.
/// </summary>
/// <remarks>
/// A file system that cannot name its files raises <see cref="PlatformNotSupportedException"/> with
/// <see cref="Unavailable"/>; a missing path reads as null. On Windows, when a path opens but no id can be read and
/// <c>pathFallback</c> is set, the identity is the canonical path, folded for case, in <see cref="CanonicalPath"/>.
/// </remarks>
public readonly partial record struct FileIdentity(ulong Volume, ulong Index, ulong IndexHigh = 0, uint LinkCount = 0,
    long BirthTicks = 0, string? CanonicalPath = null)
{
    /// <summary>The message of the refusal raised when the file system cannot name its files.</summary>
    public const string Unavailable = "file-identity-unavailable";

    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const int AtCurrentWorkingDirectory = -100;
    private const uint StatxLinkCount = 0x4;
    private const uint StatxOwner = 0x8;
    private const uint StatxInode = 0x100;
    private const uint StatxBirthTime = 0x800;

    /// <summary>Reads the identity of the file at a path, or null when it does not exist.</summary>
    /// <param name="path">The file to name.</param>
    /// <param name="followLinks">Whether a link is followed to its target; false names the link itself on Unix.</param>
    /// <param name="pathFallback">Whether a Windows file whose ids cannot be read is named by its canonical path.</param>
    public static FileIdentity? Read(string path, bool followLinks = true, bool pathFallback = false)
    {
        path = MachineScope.FullPath(path);
        if (HostPlatform.IsWindows) return ReadWindows(path, pathFallback);
        if (HostPlatform.IsLinux) return ReadLinux(AtCurrentWorkingDirectory, path, followLinks ? 0 : AtSymlinkNoFollow, path);
        if (HostPlatform.IsMacOS) return ReadMac(path, followLinks);
        throw new PlatformNotSupportedException(Unavailable);
    }

    /// <summary>Reads the identity of the file an open handle holds.</summary>
    public static FileIdentity Read(SafeFileHandle handle)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            if (HostPlatform.IsWindows) return ReadWindowsHandle(handle);
            var descriptor = handle.DangerousGetHandle().ToInt32();
            if (HostPlatform.IsLinux)
                return ReadLinux(descriptor, string.Empty, AtEmptyPath | AtSymlinkNoFollow, "an open file")
                    ?? throw new IOException("Could not read the identity of an open file.");
            if (HostPlatform.IsMacOS) return ReadMacDescriptor(descriptor);
            throw new PlatformNotSupportedException(Unavailable);
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    /// <summary>The user id that owns the entry at a Unix path: a link's own owner, not its target's.</summary>
    [UnsupportedOSPlatform("windows")]
    internal static uint ReadUnixOwner(string path)
    {
        uint owner;
        int status;
        if (HostPlatform.IsMacOS)
        {
            MacStatBuffer result;
            status = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? MacLstatArm64(path, out result) : MacLstatIntel(path, out result);
            owner = result.Owner;
        }
        else
        {
            status = LinuxStatx(AtCurrentWorkingDirectory, path, AtSymlinkNoFollow, StatxOwner, out var result);
            owner = result.Owner;
        }
        if (status == 0) return owner;
        throw new IOException($"Motif could not read the owner of '{path}'. " +
            new Win32Exception(Marshal.GetLastPInvokeError()).Message);
    }

    /// <summary>The reading of a Windows file from the three ways to name it, in the order they are tried, so a test supplies each.</summary>
    internal static FileIdentity ResolveWindows(string path, bool pathFallback,
        Func<(int Error, FileIdentity Identity)> readExtended, Func<(int Error, FileIdentity Identity)> readLegacy,
        Func<string?> readCanonicalPath)
    {
        var (extendedError, extended) = readExtended();
        var (legacyError, legacy) = readLegacy();
        if (extendedError == 0)
            return legacyError == 0 ? extended with { LinkCount = legacy.LinkCount, BirthTicks = legacy.BirthTicks } : extended;
        if (legacyError == 0) return legacy;
        if (!pathFallback) throw WindowsError(legacyError, path);
        return WindowsPathIdentity(readCanonicalPath() ?? path);
    }

    [SupportedOSPlatform("linux")]
    private static FileIdentity? ReadLinux(int directory, string path, int flags, string described)
    {
        StatxBuffer result;
        try
        {
            if (LinuxStatx(directory, path, flags, StatxLinkCount | StatxInode | StatxBirthTime, out result) != 0)
                return UnixFailure(Marshal.GetLastPInvokeError(), described, unsupported: [22, 38, 95]);
        }
        catch (EntryPointNotFoundException exception)
        {
            throw new PlatformNotSupportedException(Unavailable, exception);
        }
        if ((result.Mask & (StatxInode | StatxLinkCount)) != (StatxInode | StatxLinkCount))
            throw new PlatformNotSupportedException(Unavailable);
        // STATX_BTIME is absent from the mask on file systems that keep no birth time.
        var birth = (result.Mask & StatxBirthTime) == 0 ? 0 : DateTime.UnixEpoch.Ticks +
            result.BirthSeconds * TimeSpan.TicksPerSecond + result.BirthNanoseconds / 100;
        return new FileIdentity(((ulong)result.DeviceMajor << 32) | result.DeviceMinor, result.Inode, 0, result.LinkCount, birth);
    }

    // macOS has no statx; the 64-bit-inode stat is plain stat on Apple silicon and $INODE64 on Intel.
    [SupportedOSPlatform("macos")]
    private static FileIdentity? ReadMac(string path, bool followLinks)
    {
        MacStatBuffer result;
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var status = followLinks
            ? arm ? MacStatArm64(path, out result) : MacStatIntel(path, out result)
            : arm ? MacLstatArm64(path, out result) : MacLstatIntel(path, out result);
        return MacResult(status, Marshal.GetLastPInvokeError(), result, path);
    }

    [SupportedOSPlatform("macos")]
    private static FileIdentity ReadMacDescriptor(int descriptor)
    {
        MacStatBuffer result;
        var status = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? MacFstatArm64(descriptor, out result)
            : MacFstatIntel(descriptor, out result);
        return MacResult(status, Marshal.GetLastPInvokeError(), result, "an open file")
            ?? throw new IOException("Could not read the identity of an open file.");
    }

    [SupportedOSPlatform("macos")]
    private static FileIdentity? MacResult(int status, int error, MacStatBuffer result, string described) =>
        status != 0 ? UnixFailure(error, described, unsupported: [22, 45, 78])
            : new FileIdentity((uint)result.Device, result.Inode, 0, result.LinkCount);

    // A missing file reads as null; a denied one is a permission failure; a file system without ids is unsupported.
    private static FileIdentity? UnixFailure(int error, string described, int[] unsupported)
    {
        if (error is 2 or 20) return null;
        var cause = new Win32Exception(error);
        if (Array.IndexOf(unsupported, error) >= 0) throw new PlatformNotSupportedException(Unavailable, cause);
        var message = $"Motif could not identify file '{described}'. {cause.Message}";
        throw error is 1 or 13 ? new UnauthorizedAccessException(message, cause) : new IOException(message, cause);
    }

    [SupportedOSPlatform("windows")]
    private static FileIdentity? ReadWindows(string path, bool pathFallback)
    {
        const uint readAttributes = 0x80;
        const uint openExisting = 3;

        // Attribute access can query a file ID even while LibLCM denies data sharing.
        using var handle = CreateFile(ExtendedWindowsPath(path), readAttributes,
            FileShare.ReadWrite | FileShare.Delete, 0, openExisting, 0, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3) return null;
            return pathFallback ? WindowsPathIdentity(path) : throw WindowsError(error, path);
        }
        return ReadWindowsOpened(handle, path, pathFallback);
    }

    [SupportedOSPlatform("windows")]
    private static FileIdentity ReadWindowsHandle(SafeFileHandle handle) => ReadWindowsOpened(handle, "an open file", pathFallback: false);

    [SupportedOSPlatform("windows")]
    private static FileIdentity ReadWindowsOpened(SafeFileHandle handle, string path, bool pathFallback)
    {
        const int fileIdInfo = 18;
        return ResolveWindows(path, pathFallback,
            () => GetFileInformation(handle, fileIdInfo, out var id, Marshal.SizeOf<WindowsFileId>())
                ? (0, new(id.Volume, id.Low, id.High)) : (Marshal.GetLastPInvokeError(), default),
            () => GetLegacyFileInformation(handle, out var legacy)
                ? (0, new(legacy.VolumeSerialNumber, ((ulong)legacy.FileIndexHigh << 32) | legacy.FileIndexLow, 0,
                    legacy.NumberOfLinks, (long)(((ulong)legacy.CreationTimeHigh << 32) | legacy.CreationTimeLow)))
                : (Marshal.GetLastPInvokeError(), default),
            () => ReadCanonicalWindowsPath(handle));
    }

    private static FileIdentity WindowsPathIdentity(string path)
    {
        const string extendedUnc = @"\\?\UNC\";
        if (path.StartsWith(extendedUnc, StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[extendedUnc.Length..];
        else if (path.Length >= 6 && path[5] == ':' &&
            (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)))
            path = path[4..];
        return new(0, 0, CanonicalPath: path.ToUpperInvariant());
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string? ReadCanonicalWindowsPath(SafeFileHandle handle)
    {
        Span<char> path = stackalloc char[260];
        fixed (char* buffer = path)
        {
            var length = GetFinalPathName(handle, buffer, (uint)path.Length, 0);
            if (length == 0 || length > 32768) return null;
            if (length < path.Length) return new string(path[..(int)length]);
            path = new char[length];
        }
        fixed (char* buffer = path)
        {
            var length = GetFinalPathName(handle, buffer, (uint)path.Length, 0);
            return length == 0 || length >= path.Length ? null : new string(path[..(int)length]);
        }
    }

    private static string ExtendedWindowsPath(string path)
    {
        if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    private static Exception WindowsError(int error, string path)
    {
        var cause = new Win32Exception(error);
        if (error is 1 or 50 or 120) return new PlatformNotSupportedException(Unavailable, cause);
        var message = $"Motif could not identify file '{path}'. {cause.Message}";
        return error == 5 ? new UnauthorizedAccessException(message, cause) : new IOException(message, cause);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxBuffer
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStatBuffer
    {
        [FieldOffset(0)] public int Device;
        [FieldOffset(6)] public ushort LinkCount;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(16)] public uint Owner;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileId
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int LinuxStatx(int directory, string path, int flags, uint mask, out StatxBuffer result);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MacStatArm64(string path, out MacStatBuffer result);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MacStatIntel(string path, out MacStatBuffer result);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MacLstatArm64(string path, out MacStatBuffer result);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MacLstatIntel(string path, out MacStatBuffer result);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacFstatArm64(int descriptor, out MacStatBuffer result);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacFstatIntel(int descriptor, out MacStatBuffer result);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        uint creation, uint attributes, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformation(SafeFileHandle handle, int kind, out WindowsFileId id, int size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLegacyFileInformation(SafeFileHandle handle, out WindowsFileInformation id);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW")]
    private static unsafe partial uint GetFinalPathName(SafeFileHandle handle, char* buffer, uint length, uint flags);
}
