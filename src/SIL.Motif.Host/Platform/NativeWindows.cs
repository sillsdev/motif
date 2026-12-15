using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SIL.Motif.Host.Platform;

/// <summary>The Windows system calls outside process containment, declared once so no other file imports from a system library.</summary>
internal static class NativeWindows
{
    [DllImport("kernel32.dll")]
    internal static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    internal static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    internal static extern int WerSetFlags(uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateHardLinkW(string link, string existing, IntPtr securityAttributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern SafeFileHandle OpenExecutable(string path, uint access, FileShare sharing,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = false)]
    internal static extern IntPtr SendMessageTimeout(
        IntPtr window, uint message, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
}
