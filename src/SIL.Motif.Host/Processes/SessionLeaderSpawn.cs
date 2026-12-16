using SIL.Motif.Host.Platform;
using SIL.Motif.Host.PanGloss;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SIL.Motif.Host.Processes;

/// <summary>The one place that starts a Unix child as a session leader from its first instruction, with its output already in a file.</summary>
[UnsupportedOSPlatform("windows")]
internal static partial class SessionLeaderSpawn
{
    // Flag values from glibc spawn.h and Apple sys/spawn.h, which differ.
    // macOS also closes inherited descriptors; Linux marks them close-on-exec before the spawn.
    private static short Flags => HostPlatform.IsLinux ? (short)0x80 : (short)(0x400 | 0x4000);
    private static int Create => HostPlatform.IsLinux ? 0x40 : 0x200;
    private static int Append => HostPlatform.IsLinux ? 0x400 : 0x8;
    private const int WriteOnly = 1;
    private const int LogMode = 0x1a4;
    private const int Interrupted = 4;
    private const string NullDevice = "/dev/null";

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int FileActionsAddOpen(IntPtr actions, int descriptor, string path, int flags, int mode);

    /// <summary>The new process id; the child reads nothing, and its output and error append to <paramref name="logPath"/> or go nowhere.</summary>
    /// <exception cref="Win32Exception">posix_spawn or one of its setup calls refused, with the errno.</exception>
    internal static int Start(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string? logPath)
    {
        var actions = Marshal.AllocHGlobal(1024);
        var attributes = Marshal.AllocHGlobal(1024);
        var path = IntPtr.Zero;
        var argv = IntPtr.Zero;
        var envp = IntPtr.Zero;
        IntPtr[] argumentStrings = [], environmentStrings = [];
        var actionsReady = false;
        var attributesReady = false;
        try
        {
            Check(UnixNative.SpawnFileActionsInit(actions), "initializing file actions");
            actionsReady = true;
            Check(FileActionsAddOpen(actions, 0, NullDevice, 0, 0), "opening standard input");
            Check(FileActionsAddOpen(actions, 1, logPath ?? NullDevice, WriteOnly | (logPath is null ? 0 : Create | Append), LogMode),
                "opening the start log");
            Check(UnixNative.SpawnFileActionsAddDup2(actions, 1, 2), "pointing standard error at the start log");
            Check(UnixNative.SpawnAttributesInit(attributes), "initializing attributes");
            attributesReady = true;
            Check(UnixNative.SpawnAttributesSetFlags(attributes, Flags), "requesting a session of its own");

            path = UnixNative.Utf8(program);
            argv = UnixNative.StringVector([program, .. arguments], out argumentStrings);
            envp = UnixNative.StringVector([.. environment.Select(pair => pair.Key + "=" + pair.Value)], out environmentStrings);
            var error = UnixNative.Spawn(out var processId, path, actions, attributes, argv, envp);
            if (error != 0) throw new Win32Exception(error, $"posix_spawn refused '{program}' (errno {error}): {new Win32Exception(error).Message}");
            return processId;
        }
        finally
        {
            if (attributesReady) _ = UnixNative.SpawnAttributesDestroy(attributes);
            if (actionsReady) _ = UnixNative.SpawnFileActionsDestroy(actions);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(actions);
            if (path != IntPtr.Zero) Marshal.FreeHGlobal(path);
            if (argv != IntPtr.Zero) UnixNative.FreeVector(argv, argumentStrings);
            if (envp != IntPtr.Zero) UnixNative.FreeVector(envp, environmentStrings);
        }
    }

    /// <summary>Reaps the child when it ends, so a long-lived caller leaves no zombie.</summary>
    internal static void ReapInBackground(int processId) =>
        new Thread(() =>
        {
            int result;
            do result = UnixNative.WaitPid(processId, out _, 0);
            while (result < 0 && UnixNative.LastError == Interrupted);
        }, maxStackSize: 64 * 1024) { IsBackground = true, Name = "reap " + processId }.Start();

    private static void Check(int error, string operation)
    {
        if (error != 0) throw new Win32Exception(error, $"Could not start the detached child while {operation} (errno {error}).");
    }
}
