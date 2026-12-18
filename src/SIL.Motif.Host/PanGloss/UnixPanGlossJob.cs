using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SIL.Motif.Host.Timing;
using System.Text;

namespace SIL.Motif.Host.PanGloss;

[SupportedOSPlatform("linux")]
internal sealed class LinuxPanGlossJob(ulong? memoryLimitBytes) : UnixPanGlossJob(memoryLimitBytes, linux: true);

[SupportedOSPlatform("macos")]
internal sealed class MacPanGlossJob(ulong? memoryLimitBytes) : UnixPanGlossJob(memoryLimitBytes, linux: false);

internal class UnixPanGlossJob : PanGlossContainmentJob
{
    private const string ShellPath = "/bin/sh";
    private const short SpawnSetProcessGroup = 2;
    private const int KillSignal = 9;
    private const int InterruptSignal = 2;

    /// <summary>The wrapper reads this to end of file; the parent holds the only write end.</summary>
    private const int ParentWatchDescriptor = 9;
    private readonly bool _linux;
    private readonly ulong? _memoryLimitBytes;
    private readonly UnixCgroup? _cgroup;
    private readonly string? _captureDirectory;
    private readonly HashSet<int> _processGroups = [];
    private readonly object _groupsGate = new();

    /// <summary>The signal call; a test swaps it to see which groups are signalled.</summary>
    internal Func<int, int, int> Signal { get; set; } = UnixNative.Kill;
    private bool _disposed;

    internal UnixPanGlossJob(ulong? memoryLimitBytes, bool linux, string? captureDirectory = null)
        : this(memoryLimitBytes, linux, TryCreateCgroup(memoryLimitBytes, linux), captureDirectory)
    {
    }

    /// <summary>A job that takes the no-cgroup path even where a delegated cgroup exists.</summary>
    internal static UnixPanGlossJob WithoutCgroup(ulong? memoryLimitBytes, bool linux) =>
        new(memoryLimitBytes, linux, cgroup: null, captureDirectory: null);

    private UnixPanGlossJob(ulong? memoryLimitBytes, bool linux, UnixCgroup? cgroup, string? captureDirectory)
        : base(CreateReport(memoryLimitBytes, linux, cgroup))
    {
        _linux = linux;
        _memoryLimitBytes = memoryLimitBytes;
        _cgroup = cgroup;
        _captureDirectory = captureDirectory;
    }

    public override PanGlossChildProcess Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (startInfo.UseShellExecute)
            throw new ArgumentException("Contained parser processes must disable shell execution.", nameof(startInfo));
        if (startInfo.ArgumentList.Count == 0 && !string.IsNullOrEmpty(startInfo.Arguments))
            throw new ArgumentException("Contained parser arguments must use ArgumentList.", nameof(startInfo));
        EnsureExecutablePathExists(startInfo);

        var interactive = startInfo.RedirectStandardInput;
        var redirectOutput = startInfo.RedirectStandardOutput;
        var redirectError = startInfo.RedirectStandardError;
        var stdout = !interactive && redirectOutput ? CreateCaptureStream(_captureDirectory) : null;
        var stderr = redirectError ? CreateCaptureStream(_captureDirectory) : null;
        var processId = 0;
        System.IO.Pipes.AnonymousPipeServerStream? inputPipe = null, outputPipe = null, watchPipe = null;
        var actions = Marshal.AllocHGlobal(1024);
        var attributes = Marshal.AllocHGlobal(1024);
        var shellPath = UnixNative.Utf8(ShellPath);
        IntPtr arguments = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;
        IntPtr[] argumentStrings = [];
        IntPtr[] environmentStrings = [];
        var watchDescriptor = ParentWatchDescriptor;
        var actionsInitialized = false;
        var attributesInitialized = false;
        try
        {
            UnixNative.CheckSpawn(UnixNative.SpawnFileActionsInit(actions), "initializing process file actions");
            actionsInitialized = true;
            if (interactive)
            {
                // A resident parser talks over pipes: requests on its standard input, replies on its standard output.
                inputPipe = new System.IO.Pipes.AnonymousPipeServerStream(
                    System.IO.Pipes.PipeDirection.Out, HandleInheritability.None);
                var readEnd = inputPipe.ClientSafePipeHandle.DangerousGetHandle().ToInt32();
                UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddDup2(actions, readEnd, 0), "redirecting standard input");
                if (redirectOutput)
                {
                    outputPipe = new System.IO.Pipes.AnonymousPipeServerStream(
                        System.IO.Pipes.PipeDirection.In, HandleInheritability.None);
                    var writeEnd = outputPipe.ClientSafePipeHandle.DangerousGetHandle().ToInt32();
                    UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddDup2(actions, writeEnd, 1), "redirecting standard output");
                }
            }
            else if (stdout is not null)
                UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddDup2(actions,
                    stdout.SafeFileHandle.DangerousGetHandle().ToInt32(), 1), "redirecting standard output");
            if (stderr is not null)
                UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddDup2(actions,
                    stderr.SafeFileHandle.DangerousGetHandle().ToInt32(), 2), "redirecting standard error");
            if (stdout is not null)
            {
                var stdoutHandle = stdout.SafeFileHandle.DangerousGetHandle().ToInt32();
                if (stdoutHandle != 1 && stdoutHandle != 2)
                    UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddClose(actions, stdoutHandle),
                        "closing the output capture handle");
            }
            if (stderr is not null)
            {
                var stderrHandle = stderr.SafeFileHandle.DangerousGetHandle().ToInt32();
                if (stderrHandle != 1 && stderrHandle != 2)
                    UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddClose(actions, stderrHandle),
                        "closing the error capture handle");
            }

            // Added last so no earlier dup or close disturbs it; the wrapper ends when this write end closes.
            watchPipe = new System.IO.Pipes.AnonymousPipeServerStream(
                System.IO.Pipes.PipeDirection.Out, HandleInheritability.None);
            var watchSource = watchPipe.ClientSafePipeHandle.DangerousGetHandle().ToInt32();
            watchDescriptor = WatchDescriptorFor(watchSource);
            UnixNative.CheckSpawn(UnixNative.SpawnFileActionsAddDup2(actions, watchSource, watchDescriptor), "watching the parent process");

            UnixNative.CheckSpawn(UnixNative.SpawnAttributesInit(attributes), "initializing process attributes");
            attributesInitialized = true;
            UnixNative.CheckSpawn(UnixNative.SpawnAttributesSetFlags(attributes, SpawnSetProcessGroup),
                "enabling process-group creation");
            UnixNative.CheckSpawn(UnixNative.SpawnAttributesSetProcessGroup(attributes, 0),
                "assigning the parser to its process group");

            var argv = new List<string> { "sh", "-c", BuildScript(startInfo, watchDescriptor, interactive), startInfo.FileName };
            argv.AddRange(startInfo.ArgumentList);
            arguments = UnixNative.StringVector(argv, out argumentStrings);
            environment = UnixNative.StringVector(BuildEnvironment(startInfo), out environmentStrings);
            UnixNative.CheckSpawn(UnixNative.Spawn(out processId, shellPath, actions, attributes,
                arguments, environment), "starting the parser");
            lock (_groupsGate) _processGroups.Add(processId);
            inputPipe?.DisposeLocalCopyOfClientHandle();
            outputPipe?.DisposeLocalCopyOfClientHandle();
            watchPipe.DisposeLocalCopyOfClientHandle();
            var child = new UnixPanGlossChildProcess(processId, stdout, stderr,
                () => KillProcessGroup(processId),
                _cgroup is null && _memoryLimitBytes is not null ? GroupMemory() : null, _memoryLimitBytes ?? 0,
                _cgroup is not null && _memoryLimitBytes is { } limit
                    ? () => UnixCgroup.ReadMemoryKill(_cgroup.Path, limit) : null, watchPipe,
                // Once the leader is reaped its pid may be reused, so a group already empty then is never signalled again.
                reaped: () => ReleaseIfEmpty(processId),
                outputEncoding: startInfo.StandardOutputEncoding,
                errorEncoding: startInfo.StandardErrorEncoding)
            { InteractiveInput = inputPipe, InteractiveOutput = outputPipe };
            return new PanGlossChildProcess(child);
        }
        catch
        {
            watchPipe?.Dispose();
            inputPipe?.Dispose();
            outputPipe?.Dispose();
            stdout?.Dispose();
            stderr?.Dispose();
            throw;
        }
        finally
        {
            if (attributesInitialized) _ = UnixNative.SpawnAttributesDestroy(attributes);
            if (actionsInitialized) _ = UnixNative.SpawnFileActionsDestroy(actions);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(shellPath);
            if (arguments != IntPtr.Zero) UnixNative.FreeVector(arguments, argumentStrings);
            if (environment != IntPtr.Zero) UnixNative.FreeVector(environment, environmentStrings);
        }
    }

    public override void Terminate(PanGlossChildProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        TerminateAll();
    }

    internal override bool Interrupt(PanGlossChildProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (_disposed || process.HasExited) return false;
        lock (_groupsGate)
            if (!_processGroups.Contains(process.Id)) return false;
        // Signal the process group (-pgid) like a terminal Ctrl+C; the parent-watch background job ignores SIGINT.
        return Signal(-process.Id, InterruptSignal) == 0;
    }

    internal override async Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken)
    {
        while (HasLiveDescendants(processId))
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        Release(processId);
    }

    private void Release(int processGroupId)
    {
        lock (_groupsGate) _processGroups.Remove(processGroupId);
    }

    private void ReleaseIfEmpty(int processGroupId)
    {
        if (Signal(-processGroupId, 0) != 0 && UnixNative.LastError == 3) Release(processGroupId);
    }

    private bool HasLiveDescendants(int processId)
    {
        if (_cgroup?.IsPopulated == true) return true;
        if (Signal(-processId, 0) != 0 && UnixNative.LastError == 3) return false;
        if (HostPlatform.IsLinux) return LinuxProcessGroupMemory.HasLiveMember(processId);
        return HostPlatform.IsMacOS && MacProcessGroupMemory.Instance.ListProcessIds(processId).Length != 0;
    }

    private bool _leaveDescendants;

    internal override void LeaveDescendantsOnDispose() => _leaveDescendants = true;

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_leaveDescendants) _cgroup?.RemoveIfEmpty();
        else
        {
            TerminateAll();
            _cgroup?.Dispose();
        }
    }

    private void TerminateAll()
    {
        if (_cgroup is not null) _cgroup.Kill();
        int[] groups;
        lock (_groupsGate) groups = [.. _processGroups];
        // An empty group is never signalled: its id may now belong to another process.
        foreach (var processGroup in groups)
        {
            if (Signal(-processGroup, 0) != 0 && UnixNative.LastError == 3) { Release(processGroup); continue; }
            KillProcessGroup(processGroup);
        }
    }

    private IProcessGroupMemory GroupMemory()
    {
        if (_linux && HostPlatform.IsLinux) return new LinuxProcessGroupMemory();
        if (!_linux && HostPlatform.IsMacOS) return MacProcessGroupMemory.Instance;
        throw new PlatformNotSupportedException("Parser memory sampling requires Linux or macOS.");
    }

    private void KillProcessGroup(int processGroupId)
    {
        if (Signal(-processGroupId, KillSignal) == 0) return;
        var error = UnixNative.LastError;
        if (error is not (3 or 1)) throw new IOException("Could not stop the parser process group.", error);
    }

    private string BuildScript(ProcessStartInfo startInfo, int watchDescriptor, bool interactive)
    {
        var script = new StringBuilder();
        script.Append("cd ").Append(ShellQuote(string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
            ? MachineScope.CurrentDirectory : startInfo.WorkingDirectory)).Append(" || exit 125; ");
        if (_cgroup is not null)
        {
            script.Append("printf '%s\\n' \"$$\" > ")
                .Append(ShellQuote(Path.Combine(_cgroup.Path, "cgroup.procs"))).Append(" || exit 125; ");
        }
        script.Append(ParentWatchScript(watchDescriptor, interactive));
        return script.ToString();
    }

    // dup2 onto the same number can leave close-on-exec set (macOS), so the watch fd is never the source's own.
    internal static int WatchDescriptorFor(int sourceDescriptor) =>
        sourceDescriptor == ParentWatchDescriptor ? ParentWatchDescriptor + 1 : ParentWatchDescriptor;

    // A group watcher, off the parser's stdio, reads the watch fd to EOF (parent gone or done) and ends the group.
    private static string ParentWatchScript(int fd, bool interactive) =>
        $"{{ read -r _ <&{fd}; kill -9 -$$ 2>/dev/null; }} </dev/null >/dev/null 2>&1 & exec \"$0\" \"$@\" {fd}<&-{(interactive ? "" : " </dev/null")}";

    private static List<string> BuildEnvironment(ProcessStartInfo startInfo)
    {
        return startInfo.Environment
            .Where(pair => pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value)
            .ToList();
    }

    private static FileStream CreateCaptureStream(string? captureDirectory)
    {
        if (HostPlatform.IsWindows)
            throw new PlatformNotSupportedException("Private parser captures require a Unix platform.");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 4096,
            Options = FileOptions.DeleteOnClose,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        return new FileStream(Path.Combine(captureDirectory ?? MachineScope.TempRoot,
            "motif-pangloss-" + Guid.NewGuid().ToString("N") + ".out"), options);
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static void EnsureExecutablePathExists(ProcessStartInfo startInfo)
    {
        if (!Path.IsPathRooted(startInfo.FileName) &&
            !startInfo.FileName.Contains(Path.DirectorySeparatorChar) &&
            !startInfo.FileName.Contains(Path.AltDirectorySeparatorChar)) return;
        var path = Path.IsPathRooted(startInfo.FileName)
            ? startInfo.FileName
            : Path.Combine(string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? MachineScope.CurrentDirectory : startInfo.WorkingDirectory, startInfo.FileName);
        if (!File.Exists(path) || Directory.Exists(path))
            throw new Win32Exception(2, $"Executable not found: '{startInfo.FileName}'.");
    }

    private static PanGlossContainmentReport CreateReport(ulong? memoryLimitBytes, bool linux, UnixCgroup? cgroup)
    {
        if (cgroup is not null)
            return new PanGlossContainmentReport(PanGlossCpuBudget.CpuRateHardCapBasisPoints, memoryLimitBytes,
                memoryLimitBytes is not null,
                "Linux cgroup v2 quota at half of Environment.ProcessorCount CPUs.",
                memoryLimitBytes is null
                    ? "No memory ceiling: the Linux cgroup v2 memory.max is max, by the user's choice."
                    : "Linux cgroup v2 aggregate memory.max hard limit.",
                "The child joins the cgroup before exec; cgroup.kill stops members still in that subtree.",
                ["A descendant with permission to leave the delegated cgroup and process group can escape termination."]);

        var sampled = linux
            ? "Linux process-group resident and swapped memory (RssAnon, RssShmem, VmSwap) watchdog"
            : "macOS process-group physical-footprint watchdog";
        var unavailable = linux
            ? "Without a delegated writable cgroup v2, the kernel enforces no CPU rate or memory limit; the process-group watchdog samples every 50 ms."
            : "Finite RLIMIT_DATA and RLIMIT_AS values are unavailable on macOS; the process-group watchdog samples every 50 ms.";
        return new PanGlossContainmentReport(null, memoryLimitBytes, memoryLimitBytes is not null,
            linux
                ? "No hard CPU rate limit; Motif limits batch threads and RLIMIT_CPU is not substituted."
                : "No hard CPU rate limit is available; PanGloss batch threads are limited by Motif.",
            memoryLimitBytes is { } ceiling
                ? $"{sampled}, sampled every 50 ms, with a {ceiling} byte ceiling."
                : "No memory ceiling: the process group is not sampled for memory, by the user's choice.",
            memoryLimitBytes is null
                ? "The child starts in its own process group; members are killed on close."
                : "The child starts in its own process group; members are killed on close or when sampled memory exceeds the ceiling.",
            [
                unavailable,
                "The 50 ms sampling interval can allow overshoot, and a peak released between samples can be missed.",
                "A descendant that deliberately leaves the process group can escape measurement and termination.",
            ]);
    }

    private static UnixCgroup? TryCreateCgroup(ulong? memoryLimitBytes, bool linux)
    {
        if (!linux) return null;
        var parent = UnixCgroup.FindDelegatedParent();
        if (parent is null) return null;
        var path = Path.Combine(parent, "motif-pangloss-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(path);
            if (!File.Exists(Path.Combine(path, "cgroup.kill"))) throw new IOException("cgroup.kill is unavailable.");
            File.WriteAllText(Path.Combine(path, "cpu.max"), PanGlossCpuBudget.LinuxCpuMax(Environment.ProcessorCount));
            File.WriteAllText(Path.Combine(path, "memory.max"), UnixCgroup.MemoryMaxText(memoryLimitBytes));
            var swapLimit = Path.Combine(path, "memory.swap.max");
            if (memoryLimitBytes is not null && File.Exists(swapLimit)) File.WriteAllText(swapLimit, "0");
            return new UnixCgroup(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { Directory.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }
    }
}

internal sealed class UnixPanGlossChildProcess : IPanGlossChildProcess
{
    private readonly FileStream? _stdout;
    private readonly FileStream? _stderr;
    private readonly Action _kill;
    private readonly Task<int> _waitStatus;
    private readonly PanGlossMemoryWatchdog? _memoryWatchdog;
    private readonly Func<PanGlossMemoryKill?>? _cgroupMemoryKill;
    private readonly Stream? _parentWatch;
    private readonly Action? _reaped;
    private readonly Encoding? _outputEncoding;
    private readonly Encoding? _errorEncoding;
    private int _reapedFlag;
    private bool _disposed;

    internal UnixPanGlossChildProcess(int processId, FileStream? stdout, FileStream? stderr, Action kill,
        IProcessGroupMemory? groupMemory = null, ulong memoryLimitBytes = 0,
        Func<PanGlossMemoryKill?>? cgroupMemoryKill = null, Stream? parentWatch = null, Action? reaped = null,
        Encoding? outputEncoding = null, Encoding? errorEncoding = null)
    {
        _reaped = reaped;
        _outputEncoding = outputEncoding;
        _errorEncoding = errorEncoding;
        _cgroupMemoryKill = cgroupMemoryKill;
        _parentWatch = parentWatch;
        Id = processId;
        _stdout = stdout;
        _stderr = stderr;
        _kill = kill;
        _waitStatus = RealLane.Instance.Block("waitpid", () =>
        {
            try { return WaitForExitStatus(processId); }
            // Closing the pipe once the parser has exited ends its watcher and any stray group member, with no pool hop.
            finally
            {
                // A failed close must not replace the exit status the waiters need.
                try { _parentWatch?.Dispose(); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        });
        if (groupMemory is not null)
            _memoryWatchdog = new PanGlossMemoryWatchdog(processId, memoryLimitBytes, groupMemory, kill);
    }

    public int Id { get; }
    public Stream? InteractiveInput { get; init; }
    public Stream? InteractiveOutput { get; init; }

    public int ExitCode => TerminationSignal is { } signal
        ? 128 + signal : (_waitStatus.GetAwaiter().GetResult() >> 8) & 0xff;

    public int? TerminationSignal
    {
        get
        {
            var signal = _waitStatus.GetAwaiter().GetResult() & 0x7f;
            return signal is > 0 and < 0x7f ? signal : null;
        }
    }

    public bool HasExited => Volatile.Read(ref _reapedFlag) != 0 || _waitStatus.IsCompleted;

    public async Task WaitForExitAsync(CancellationToken cancellationToken) =>
        _ = await _waitStatus.WaitAsync(cancellationToken).ConfigureAwait(false);

    public PanGlossMemoryKill? MemoryKill => _memoryWatchdog?.MemoryKill ?? _cgroupMemoryKill?.Invoke();

    public Task WaitForContainmentAsync(CancellationToken cancellationToken) =>
        _memoryWatchdog?.WaitForCompletionAsync(cancellationToken) ?? Task.CompletedTask;

    internal Task StopContainmentMonitoringAsync() => _memoryWatchdog?.StopAsync() ?? Task.CompletedTask;

    public Task<string> ReadStandardOutputAsync() => ReadAsync(_stdout, _outputEncoding);
    public async Task<string> ReadStandardErrorAsync()
    {
        var standardError = await ReadAsync(_stderr, _errorEncoding).ConfigureAwait(false);
        if (_memoryWatchdog is not null)
            await _memoryWatchdog.WaitForCompletionAsync(CancellationToken.None).ConfigureAwait(false);
        return _memoryWatchdog?.FailureReason is { } failure
            ? string.IsNullOrEmpty(standardError) ? failure : standardError + Environment.NewLine + failure
            : standardError;
    }

    public void KillProcessTree() => _kill();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _memoryWatchdog?.Dispose();
        _parentWatch?.Dispose();
        InteractiveInput?.Dispose();
        InteractiveOutput?.Dispose();
        _stdout?.Dispose();
        _stderr?.Dispose();
    }

    private int WaitForExitStatus(int processId)
    {
        int status;
        while (UnixNative.WaitPid(processId, out status, 0) < 0)
        {
            if (UnixNative.LastError == 4) continue;
            throw new IOException("Could not wait for the parser process.", UnixNative.LastError);
        }
        Interlocked.Exchange(ref _reapedFlag, 1);
        _reaped?.Invoke();
        return status;
    }

    private async Task<string> ReadAsync(FileStream? stream, Encoding? encoding)
    {
        await _waitStatus.ConfigureAwait(false);
        if (stream is null) return string.Empty;
        await stream.FlushAsync().ConfigureAwait(false);
        stream.Position = 0;
        using var reader = new StreamReader(stream, encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096, leaveOpen: true);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }
}

internal sealed class UnixCgroup(string path) : IDisposable
{
    internal string Path { get; } = path;

    /// <summary>The text for memory.max: the byte count, or <c>max</c> for no limit.</summary>
    internal static string MemoryMaxText(ulong? limitBytes) =>
        limitBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "max";

    /// <summary>
    /// A memory kill when the cgroup's kernel OOM killer removed a member, with memory.peak where the kernel
    /// keeps it; the kernel counts an OOM kill only for a breach of memory.max.
    /// </summary>
    internal static PanGlossMemoryKill? ReadMemoryKill(string cgroupPath, ulong limitBytes)
    {
        try
        {
            var events = System.IO.Path.Combine(cgroupPath, "memory.events");
            if (!File.Exists(events)) return null;
            var killed = File.ReadLines(events).Any(line =>
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length == 2 && fields[0] == "oom_kill" &&
                    ulong.TryParse(fields[1], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var count) && count > 0;
            });
            if (!killed) return null;
            var peakFile = System.IO.Path.Combine(cgroupPath, "memory.peak");
            ulong? peak = File.Exists(peakFile) &&
                ulong.TryParse(File.ReadAllText(peakFile).Trim(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var measured) ? measured : null;
            return new PanGlossMemoryKill(limitBytes, peak);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool IsPopulated => File.ReadLines(System.IO.Path.Combine(Path, "cgroup.events")).Contains("populated 1");

    internal void Kill()
    {
        var path = System.IO.Path.Combine(Path, "cgroup.kill");
        if (!File.Exists(path)) return;
        try { File.WriteAllText(path, "1"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        Kill();
        RemoveIfEmpty();
    }

    internal void RemoveIfEmpty()
    {
        try { Directory.Delete(Path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string? FindDelegatedParent()
    {
        try
        {
            var group = File.ReadLines("/proc/self/cgroup").FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal));
            if (group is null) return null;
            var current = group[3..];
            foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            {
                var separator = line.IndexOf(" - ", StringComparison.Ordinal);
                if (separator < 0) continue;
                var before = line[..separator].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var after = line[(separator + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (after.Length < 1 || after[0] != "cgroup2" || before.Length < 5) continue;
                var mountRoot = UnescapeMountPath(before[3]);
                var mountPoint = UnescapeMountPath(before[4]);
                if (current != mountRoot && !current.StartsWith(mountRoot.TrimEnd('/') + "/", StringComparison.Ordinal)) continue;
                var relative = current[mountRoot.Length..].TrimStart('/');
                var parent = MachineScope.FullPath(System.IO.Path.Combine(mountPoint, relative));
                var controllers = File.ReadAllText(System.IO.Path.Combine(parent, "cgroup.controllers"));
                var enabled = File.ReadAllText(System.IO.Path.Combine(parent, "cgroup.subtree_control"))
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(value => value.TrimStart('+')).ToArray();
                if (controllers.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("cpu", StringComparer.Ordinal) &&
                    controllers.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("memory", StringComparer.Ordinal) &&
                    enabled.Contains("cpu", StringComparer.Ordinal) && enabled.Contains("memory", StringComparer.Ordinal))
                    return parent;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return null;
    }

    private static string UnescapeMountPath(string value) => value
        .Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);
}

internal static class UnixProcessIdentity
{
    internal static uint GetEffectiveUserId() => UnixNative.GetEffectiveUserId();
    internal static int GetProcessGroupId(int processId) => UnixNative.GetProcessGroupId(processId);

    internal static bool ProcessExists(int processId)
    {
        if (UnixNative.Kill(processId, 0) == 0) return true;
        return UnixNative.LastError == 1;
    }
}
