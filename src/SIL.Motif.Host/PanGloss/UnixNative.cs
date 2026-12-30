using SIL.Motif.Host.Platform;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SIL.Motif.Host.PanGloss;

internal static partial class UnixNative
{
    internal const int LockExclusive = 2;
    internal const int LockShared = 1;
    internal const int LockNonBlocking = 4;
    internal const int LockUnlock = 8;

    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    internal static partial int GetProcessGroupId(int processId);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    internal static partial int Kill(int processId, int signal);

    [LibraryImport("libc", EntryPoint = "sigaction", SetLastError = true)]
    internal static partial int QuerySignalAction(int signal, IntPtr action, IntPtr previous);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    internal static partial int Flock(int fileDescriptor, int operation);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int fileDescriptor);

    // open is variadic, and Apple arm64 passes a variadic mode on the stack, so this import never creates a file.
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true)]
    internal static partial int Open(IntPtr path, int flags);

    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    internal static partial int WaitPid(int processId, out int status, int options);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    internal static partial int SpawnFileActionsInit(IntPtr actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    internal static partial int SpawnFileActionsDestroy(IntPtr actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    internal static partial int SpawnFileActionsAddDup2(IntPtr actions, int source, int destination);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addclose")]
    internal static partial int SpawnFileActionsAddClose(IntPtr actions, int fileDescriptor);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
    internal static partial int SpawnAttributesInit(IntPtr attributes);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    internal static partial int SpawnAttributesDestroy(IntPtr attributes);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    internal static partial int SpawnAttributesSetFlags(IntPtr attributes, short flags);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setpgroup")]
    internal static partial int SpawnAttributesSetProcessGroup(IntPtr attributes, int processGroupId);

    [LibraryImport("libc", EntryPoint = "posix_spawn")]
    internal static partial int Spawn(out int processId, IntPtr path, IntPtr actions, IntPtr attributes,
        IntPtr arguments, IntPtr environment);

    [LibraryImport("libc", EntryPoint = "sigaction")]
    internal static partial int Sigaction(int signal, IntPtr action, IntPtr oldAction);

    [LibraryImport("libc", EntryPoint = "signal")]
    internal static partial IntPtr Signal(int signal, IntPtr handler);

    [LibraryImport("libc", EntryPoint = "setsid", SetLastError = true)]
    internal static partial int SetSession();

    [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
    internal static partial int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [LibraryImport("libc", EntryPoint = "realpath", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr RealPath(string path, IntPtr resolved);

    [LibraryImport("libc", EntryPoint = "free")]
    internal static partial void Free(IntPtr pointer);

    [LibraryImport("/usr/lib/libproc.dylib", EntryPoint = "proc_pidpath", SetLastError = true)]
    internal static unsafe partial int ProcPidPath(int pid, byte* buffer, uint size);

    [LibraryImport("libproc.dylib", EntryPoint = "proc_listpids", SetLastError = true)]
    internal static partial int ProcListPids(int type, uint typeInfo, IntPtr buffer, int bufferSize);

    [LibraryImport("libproc.dylib", EntryPoint = "proc_pid_rusage", SetLastError = true)]
    internal static partial int ProcPidRusage(int processId, int flavor, IntPtr buffer);

    [DllImport("libc", EntryPoint = "access", CharSet = CharSet.Ansi)]
    internal static extern int Access(string path, int mode);

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    internal static extern int LinkUnix(string existing, string link);

    internal static IntPtr Utf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    internal static IntPtr StringVector(IReadOnlyList<string> values, out IntPtr[] strings)
    {
        strings = new IntPtr[values.Count];
        var vector = Marshal.AllocHGlobal((values.Count + 1) * IntPtr.Size);
        try
        {
            for (var index = 0; index < values.Count; index++)
            {
                strings[index] = Utf8(values[index]);
                Marshal.WriteIntPtr(vector, index * IntPtr.Size, strings[index]);
            }
            Marshal.WriteIntPtr(vector, values.Count * IntPtr.Size, IntPtr.Zero);
            return vector;
        }
        catch
        {
            foreach (var pointer in strings)
                if (pointer != IntPtr.Zero) Marshal.FreeHGlobal(pointer);
            Marshal.FreeHGlobal(vector);
            throw;
        }
    }

    internal static void FreeVector(IntPtr vector, IEnumerable<IntPtr> strings)
    {
        foreach (var pointer in strings) Marshal.FreeHGlobal(pointer);
        Marshal.FreeHGlobal(vector);
    }

    internal static void CheckSpawn(int error, string operation)
    {
        if (error != 0) throw new Win32Exception(error, $"Unix process setup failed while {operation}.");
    }

    internal static int LastError => Marshal.GetLastPInvokeError();
}

internal sealed class UnixFileLock : IDisposable
{
    private const int NotFound = 2;
    private const int AccessDenied = 13;
    private const int Interrupted = 4;
    private const int MaxAcquireAttempts = 16;

    /// <summary>Runs after opening the lock file and before calling <c>flock</c>, so a test can race an unlink.</summary>
    internal static readonly TestHook<Action<string>> BeforeFlockHook = new();

    private readonly string _lockPath;
    private readonly string _registryPath;
    private readonly bool _machineWide;
    private readonly WorkerLockAccess _access;
    private readonly bool _deleteOnRelease;
    private int _fileDescriptor = -1;
    private bool _held;
    private bool _disposed;

    internal static string GetLockPath(string name, bool machineWide) => MachineScope.GetLockPath(name, machineWide);

    internal UnixFileLock(string name, bool machineWide) : this(name, machineWide, WorkerLockAccess.Exclusive)
    {
    }

    internal UnixFileLock(string name, bool machineWide, bool deleteOnRelease)
        : this(name, machineWide, WorkerLockAccess.Exclusive)
    {
        _deleteOnRelease = deleteOnRelease;
    }

    internal UnixFileLock(string name, bool machineWide, WorkerLockAccess access)
    {
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException();
        _machineWide = machineWide;
        _access = access;
        _lockPath = GetLockPath(name, machineWide);
        _registryPath = MachineScope.GetRegistryPath(machineWide);
    }

    internal bool TryAcquire()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_held) return true;

        var registryDescriptor = OpenAndAcquireRegistry(_registryPath, _machineWide);
        var lockDescriptor = -1;
        try
        {
            var access = _access == WorkerLockAccess.Shared ? UnixNative.LockShared : UnixNative.LockExclusive;
            for (var attempt = 0; attempt < MaxAcquireAttempts; attempt++)
            {
                lockDescriptor = OpenFile(_lockPath, _machineWide, "worker lock file");
                if (lockDescriptor < 0) continue;
                BeforeFlockHook.Value?.Invoke(_lockPath);
                if (UnixNative.Flock(lockDescriptor, access | UnixNative.LockNonBlocking) != 0)
                {
                    var error = UnixNative.LastError;
                    if (error is 11 or 35) return false;
                    throw new IOException("Could not acquire the worker lock.", error);
                }

                // Verify the locked inode is still the one at _lockPath; retry if unlinked or replaced before flock.
                if (MatchesPath(lockDescriptor, _lockPath))
                {
                    RefreshLastWriteTime(lockDescriptor);
                    _fileDescriptor = lockDescriptor;
                    lockDescriptor = -1;
                    _held = true;
                    return true;
                }

                _ = UnixNative.Close(lockDescriptor);
                lockDescriptor = -1;
            }

            throw new IOException($"Could not acquire worker lock file '{_lockPath}' after repeated replacement.");
        }
        finally
        {
            if (lockDescriptor >= 0) _ = UnixNative.Close(lockDescriptor);
            _ = UnixNative.Close(registryDescriptor);
        }
    }

    internal void Release()
    {
        if (!_held) return;

        Exception? failure = null;
        var registryDescriptor = -1;
        try
        {
            // Held under the registry, so no waiter locks a deleted file.
            if (_deleteOnRelease)
            {
                registryDescriptor = OpenAndAcquireRegistry(_registryPath, _machineWide);
                if (MatchesPath(_fileDescriptor, _lockPath))
                {
                    try { File.Delete(_lockPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            if (UnixNative.Flock(_fileDescriptor, UnixNative.LockUnlock) != 0)
                failure = new IOException("Could not release the worker lock.", UnixNative.LastError);
        }
        finally
        {
            _held = false;
            _ = UnixNative.Close(_fileDescriptor);
            _fileDescriptor = -1;
            if (registryDescriptor >= 0) _ = UnixNative.Close(registryDescriptor);
        }

        if (failure is not null) throw failure;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Release();
        _disposed = true;
    }

    // .NET's own open passes the mode correctly on every ABI; the umask is overridden once the file exists.
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void CreateIfMissing(string lockPath, UnixFileMode mode)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(lockPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.ReadWrite | FileShare.Delete,
                UnixCreateMode = mode,
            });
        }
        catch (IOException) when (Path.Exists(lockPath) || File.ResolveLinkTarget(lockPath, false) is not null)
        {
            return;
        }
        using (stream)
        {
            File.SetUnixFileMode(stream.SafeFileHandle, mode);
        }
    }

    private static int OpenFile(string path, bool machineWide, string description)
    {
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException();
        var folder = Path.GetDirectoryName(path)!;
        var mode = machineWide ? (UnixFileMode)0x1b6 : (UnixFileMode)0x180;
        try
        {
            MachineScope.PrepareLockFolder(folder);
            CreateIfMissing(path, mode);
        }
        catch (Exception exception) when (LockFolderUnwritableException.Means(exception))
        {
            throw new LockFolderUnwritableException(folder, exception);
        }
        var nativePath = UnixNative.Utf8(path);
        try
        {
            var descriptor = OpenRetryingInterrupts(nativePath, 2 | CloseOnExec | NoFollow);
            if (descriptor >= 0) return descriptor;

            var error = UnixNative.LastError;
            if (error == NotFound) return -1;
            // Another user's lock file is that file's problem, and the message below names it.
            if (LockFolderUnwritableException.Means(error) && !(error == AccessDenied && File.Exists(path)))
                throw new LockFolderUnwritableException(folder);
            var errorName = error == AccessDenied ? " (EACCES)" : string.Empty;
            var recovery = error == AccessDenied
                ? " Check the file's owner and read/write permissions; remove it only if it is stale."
                : string.Empty;
            throw new IOException(
                $"Could not open {description} '{path}' (errno {error}{errorName}).{recovery}", error);
        }
        finally
        {
            Marshal.FreeHGlobal(nativePath);
        }
    }

    private static int OpenAndAcquireRegistry(string path, bool machineWide)
    {
        for (var attempt = 0; attempt < MaxAcquireAttempts; attempt++)
        {
            var descriptor = OpenFile(path, machineWide, "worker lock registry");
            if (descriptor < 0) continue;
            try
            {
                AcquireRegistry(descriptor);
                if (MatchesPath(descriptor, path))
                {
                    RefreshLastWriteTime(descriptor);
                    var acquired = descriptor;
                    descriptor = -1;
                    return acquired;
                }
            }
            finally
            {
                if (descriptor >= 0) _ = UnixNative.Close(descriptor);
            }
        }
        throw new IOException($"Could not acquire worker lock registry '{path}' after repeated replacement.");
    }

    private static bool MatchesPath(int descriptor, string path)
    {
        try
        {
            using var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: false);
            var openIdentity = FileIdentity.Read(handle);
            var pathIdentity = FileIdentity.Read(path, followLinks: false);
            return pathIdentity is { } current &&
                current.Volume == openIdentity.Volume &&
                current.Index == openIdentity.Index;
        }
        catch (PlatformNotSupportedException)
        {
            return true;
        }
    }

    private static void RefreshLastWriteTime(int descriptor)
    {
        try
        {
            using var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: false);
            File.SetLastWriteTimeUtc(handle, DateTime.UtcNow);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void AcquireRegistry(int fileDescriptor)
    {
        while (UnixNative.Flock(fileDescriptor, UnixNative.LockExclusive) != 0)
        {
            var error = UnixNative.LastError;
            if (error == Interrupted) continue;
            throw new IOException("Could not coordinate worker lock file access.", error);
        }
    }

    private static int OpenRetryingInterrupts(IntPtr path, int flags)
    {
        int descriptor;
        do descriptor = UnixNative.Open(path, flags);
        while (descriptor < 0 && UnixNative.LastError == Interrupted);
        return descriptor;
    }

    private static int CloseOnExec => HostPlatform.IsLinux ? 0x80000 : 0x1000000;
    private static int NoFollow => HostPlatform.IsLinux ? 0x20000 : 0x100;
}
