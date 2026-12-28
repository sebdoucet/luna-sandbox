using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LunaTerminalBridge;

internal interface ISessionProcess : IDisposable
{
    void StartReading(Action<string> onOutput, Action<int?> onExit);
    void Write(ReadOnlySpan<byte> data);
    void Resize(int cols, int rows);
    void Kill();
}

internal static class SessionProcessFactory
{
    public static bool IsNativePtySupported => OperatingSystem.IsLinux();

    public static ISessionProcess Start(
        string command,
        string cwd,
        int cols,
        int rows,
        IReadOnlyDictionary<string, string> envOverrides,
        IReadOnlyCollection<string> envRemovals)
    {
        if (OperatingSystem.IsLinux())
        {
            return LinuxPtyProcess.Start(command, cwd, cols, rows, envOverrides, envRemovals);
        }

        return PipeSessionProcess.Start(command, cwd, envOverrides, envRemovals);
    }
}

/// <summary>
/// Pure C# Linux PTY process using glibc <c>posix_openpt</c> + <c>posix_spawnp</c>
/// (<c>POSIX_SPAWN_SETSID</c> + controlling-terminal <c>addopen</c>) + direct
/// <c>ioctl(TIOCSWINSZ)</c> / <c>kill(-pid, SIGWINCH)</c>.
/// Safe inside multithreaded .NET / NativeAOT processes with zero helper binaries or FIFOs.
/// </summary>
internal sealed partial class LinuxPtyProcess : ISessionProcess
{
    private const int O_RDWR = 0x0002;
    private const int O_NOCTTY = 0x0100;
    private const int O_CLOEXEC = 0x80000;

    private const nuint TIOCSWINSZ = 0x5414;

    private const short POSIX_SPAWN_SETSIGDEF = 0x04;
    private const short POSIX_SPAWN_SETSIGMASK = 0x08;
    private const short POSIX_SPAWN_SETSID = 0x80;

    private const int SIGHUP = 1;
    private const int SIGINT = 2;
    private const int SIGQUIT = 3;
    private const int SIGKILL = 9;
    private const int SIGPIPE = 13;
    private const int SIGTERM = 15;
    private const int SIGCHLD = 17;
    private const int SIGWINCH = 28;

    private const int EINTR = 4;
    private const int WNOHANG = 1;

    private const short POLLIN = 0x0001;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;

    // Generous sizes for glibc opaque structs on x86_64 and arm64 (actual: 336, 80, 128 bytes)
    private const int SpawnAttrSize = 512;
    private const int SpawnFileActionsSize = 256;
    private const int SigSetSize = 128;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort ws_row;
        public ushort ws_col;
        public ushort ws_xpixel;
        public ushort ws_ypixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [LibraryImport("libc", EntryPoint = "posix_openpt", SetLastError = true)]
    private static partial int NativePosixOpenPt(int flags);

    [LibraryImport("libc", EntryPoint = "grantpt", SetLastError = true)]
    private static partial int NativeGrantPt(int fd);

    [LibraryImport("libc", EntryPoint = "unlockpt", SetLastError = true)]
    private static partial int NativeUnlockPt(int fd);

    [LibraryImport("libc", EntryPoint = "ptsname_r", SetLastError = true)]
    private static unsafe partial int NativePtsNameR(int fd, byte* buf, nuint buflen);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeOpen(string pathname, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int NativeClose(int fd);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static unsafe partial nint NativeRead(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint NativeWrite(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int NativePoll(ref PollFd fds, nuint nfds, int timeout);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int NativeIoctlWinSize(int fd, nuint request, ref WinSize ws);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int NativeKill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static partial int NativeWaitPid(int pid, out int status, int options);

    [LibraryImport("libc", EntryPoint = "sigemptyset")]
    private static unsafe partial int NativeSigEmptySet(byte* set);

    [LibraryImport("libc", EntryPoint = "sigaddset")]
    private static unsafe partial int NativeSigAddSet(byte* set, int signum);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static unsafe partial int NativeSpawnAttrInit(byte* attr);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static unsafe partial int NativeSpawnAttrDestroy(byte* attr);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static unsafe partial int NativeSpawnAttrSetFlags(byte* attr, short flags);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigmask")]
    private static unsafe partial int NativeSpawnAttrSetSigMask(byte* attr, byte* sigmask);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigdefault")]
    private static unsafe partial int NativeSpawnAttrSetSigDefault(byte* attr, byte* sigdefault);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static unsafe partial int NativeFileActionsInit(byte* actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static unsafe partial int NativeFileActionsDestroy(byte* actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addopen", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int NativeFileActionsAddOpen(byte* actions, int fd, string path, int oflag, uint mode);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static unsafe partial int NativeFileActionsAddDup2(byte* actions, int fd, int newfd);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int NativeFileActionsAddChdir(byte* actions, string path);

    [LibraryImport("libc", EntryPoint = "posix_spawnp", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int NativePosixSpawnP(
        out int pid,
        string file,
        byte* fileActions,
        byte* attrp,
        nint* argv,
        nint* envp);

    private readonly object _fdLock = new();
    private readonly int _childPid;
    private int _masterFd;
    private volatile bool _stopRequested;
    private volatile bool _exited;
    private bool _disposed;

    private LinuxPtyProcess(int masterFd, int childPid)
    {
        _masterFd = masterFd;
        _childPid = childPid;
    }

    public static unsafe LinuxPtyProcess Start(
        string command,
        string cwd,
        int cols,
        int rows,
        IReadOnlyDictionary<string, string> envOverrides,
        IReadOnlyCollection<string> envRemovals)
    {
        var masterFd = NativePosixOpenPt(O_RDWR | O_NOCTTY | O_CLOEXEC);
        if (masterFd < 0)
        {
            throw new BridgeException(500, $"posix_openpt failed (errno={Marshal.GetLastPInvokeError()}).");
        }

        var slaveFd = -1;
        var spawnSucceeded = false;

        try
        {
            if (NativeGrantPt(masterFd) != 0)
            {
                throw new BridgeException(500, $"grantpt failed (errno={Marshal.GetLastPInvokeError()}).");
            }
            if (NativeUnlockPt(masterFd) != 0)
            {
                throw new BridgeException(500, $"unlockpt failed (errno={Marshal.GetLastPInvokeError()}).");
            }

            var nameBuf = stackalloc byte[256];
            if (NativePtsNameR(masterFd, nameBuf, 256) != 0)
            {
                throw new BridgeException(500, $"ptsname_r failed (errno={Marshal.GetLastPInvokeError()}).");
            }

            var slavePath = Marshal.PtrToStringUTF8((nint)nameBuf)
                ?? throw new BridgeException(500, "Failed to decode PTY slave device path.");

            // Hold slave open with O_NOCTTY across posix_spawnp to avoid early-read EIO races
            // while still letting the child claim the PTY as its controlling terminal.
            slaveFd = NativeOpen(slavePath, O_RDWR | O_NOCTTY | O_CLOEXEC, 0);
            if (slaveFd < 0)
            {
                throw new BridgeException(500, $"open({slavePath}) failed (errno={Marshal.GetLastPInvokeError()}).");
            }

            var initialWs = new WinSize
            {
                ws_row = (ushort)rows,
                ws_col = (ushort)cols,
                ws_xpixel = 0,
                ws_ypixel = 0
            };
            NativeIoctlWinSize(masterFd, TIOCSWINSZ, ref initialWs);

            var childPid = SpawnWithPty(slavePath, command, cwd, envOverrides, envRemovals);
            spawnSucceeded = true;
            return new LinuxPtyProcess(masterFd, childPid);
        }
        finally
        {
            if (slaveFd >= 0)
            {
                NativeClose(slaveFd);
            }
            if (!spawnSucceeded)
            {
                NativeClose(masterFd);
            }
        }
    }

    private static unsafe int SpawnWithPty(
        string slavePath,
        string command,
        string cwd,
        IReadOnlyDictionary<string, string> envOverrides,
        IReadOnlyCollection<string> envRemovals)
    {
        var attr = stackalloc byte[SpawnAttrSize];
        var actions = stackalloc byte[SpawnFileActionsSize];
        var emptySigMask = stackalloc byte[SigSetSize];
        var defaultSigs = stackalloc byte[SigSetSize];

        new Span<byte>(attr, SpawnAttrSize).Clear();
        new Span<byte>(actions, SpawnFileActionsSize).Clear();
        new Span<byte>(emptySigMask, SigSetSize).Clear();
        new Span<byte>(defaultSigs, SigSetSize).Clear();

        var attrInit = false;
        var actionsInit = false;

        var argvStrings = new[] { "/bin/bash", "-lc", command };
        var envList = BuildEnvironment(envOverrides, envRemovals);

        var argvPtrs = new nint[argvStrings.Length + 1];
        var envpPtrs = new nint[envList.Count + 1];

        try
        {
            CheckPosixRc(NativeSpawnAttrInit(attr), "posix_spawnattr_init");
            attrInit = true;
            CheckPosixRc(NativeFileActionsInit(actions), "posix_spawn_file_actions_init");
            actionsInit = true;

            NativeSigEmptySet(emptySigMask);
            NativeSigEmptySet(defaultSigs);
            NativeSigAddSet(defaultSigs, SIGHUP);
            NativeSigAddSet(defaultSigs, SIGINT);
            NativeSigAddSet(defaultSigs, SIGQUIT);
            NativeSigAddSet(defaultSigs, SIGPIPE);
            NativeSigAddSet(defaultSigs, SIGTERM);
            NativeSigAddSet(defaultSigs, SIGCHLD);

            CheckPosixRc(
                NativeSpawnAttrSetFlags(attr, (short)(POSIX_SPAWN_SETSID | POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_SETSIGDEF)),
                "posix_spawnattr_setflags");
            CheckPosixRc(NativeSpawnAttrSetSigMask(attr, emptySigMask), "posix_spawnattr_setsigmask");
            CheckPosixRc(NativeSpawnAttrSetSigDefault(attr, defaultSigs), "posix_spawnattr_setsigdefault");

            // Opening slavePath onto fd 0 without O_NOCTTY after POSIX_SPAWN_SETSID
            // automatically attaches it as the new session's controlling terminal on Linux.
            CheckPosixRc(NativeFileActionsAddOpen(actions, 0, slavePath, O_RDWR, 0), "posix_spawn_file_actions_addopen");
            CheckPosixRc(NativeFileActionsAddDup2(actions, 0, 1), "posix_spawn_file_actions_adddup2(1)");
            CheckPosixRc(NativeFileActionsAddDup2(actions, 0, 2), "posix_spawn_file_actions_adddup2(2)");
            CheckPosixRc(NativeFileActionsAddChdir(actions, cwd), "posix_spawn_file_actions_addchdir_np");

            for (var i = 0; i < argvStrings.Length; i++)
            {
                argvPtrs[i] = Marshal.StringToCoTaskMemUTF8(argvStrings[i]);
            }
            for (var i = 0; i < envList.Count; i++)
            {
                envpPtrs[i] = Marshal.StringToCoTaskMemUTF8(envList[i]);
            }

            int pid;
            fixed (nint* argvPtr = argvPtrs)
            fixed (nint* envpPtr = envpPtrs)
            {
                var rc = NativePosixSpawnP(out pid, "/bin/bash", actions, attr, argvPtr, envpPtr);
                CheckPosixRc(rc, "posix_spawnp");
            }

            return pid;
        }
        finally
        {
            for (var i = 0; i < argvPtrs.Length; i++)
            {
                if (argvPtrs[i] != 0) Marshal.FreeCoTaskMem(argvPtrs[i]);
            }
            for (var i = 0; i < envpPtrs.Length; i++)
            {
                if (envpPtrs[i] != 0) Marshal.FreeCoTaskMem(envpPtrs[i]);
            }
            if (actionsInit) NativeFileActionsDestroy(actions);
            if (attrInit) NativeSpawnAttrDestroy(attr);
        }
    }

    public void StartReading(Action<string> onOutput, Action<int?> onExit)
    {
        var readTask = Task.Factory.StartNew(
            () => PumpMasterLoop(onOutput),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        var waitTask = Task.Factory.StartNew(
            WaitForChildExit,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        _ = Task.Run(async () =>
        {
            int? exitCode = null;
            try
            {
                exitCode = await waitTask;
                await readTask;
            }
            catch
            {
                // Ignore race during forced teardown
            }
            finally
            {
                CloseMasterFd();
                onExit(exitCode);
            }
        });
    }

    private unsafe void PumpMasterLoop(Action<string> onOutput)
    {
        var buf = new byte[4096];
        var charBuf = new char[4096];
        var decoder = Encoding.UTF8.GetDecoder();

        fixed (byte* bufPtr = buf)
        {
            while (!_stopRequested)
            {
                int fd;
                lock (_fdLock)
                {
                    fd = _masterFd;
                }
                if (fd < 0) break;

                var pfd = new PollFd { fd = fd, events = POLLIN, revents = 0 };
                var ready = NativePoll(ref pfd, 1, 250);
                if (ready < 0)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err == EINTR) continue;
                    break;
                }
                if (ready == 0)
                {
                    continue;
                }

                if ((pfd.revents & POLLIN) != 0)
                {
                    var n = NativeRead(fd, bufPtr, (nuint)buf.Length);
                    if (n > 0)
                    {
                        var chars = decoder.GetChars(buf, 0, (int)n, charBuf, 0, flush: false);
                        if (chars > 0)
                        {
                            onOutput(new string(charBuf, 0, chars));
                        }
                        // Drain remaining kernel PTY buffer before acting on POLLHUP
                        continue;
                    }
                    if (n == 0) break;

                    var err = Marshal.GetLastPInvokeError();
                    if (err == EINTR) continue;
                    // EIO indicates the slave side closed (normal PTY EOF on Linux)
                    break;
                }

                if ((pfd.revents & (POLLHUP | POLLERR | POLLNVAL)) != 0)
                {
                    break;
                }
            }
        }
    }

    private int? WaitForChildExit()
    {
        while (true)
        {
            var waited = NativeWaitPid(_childPid, out var status, 0);
            if (waited < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err == EINTR) continue;
                _exited = true;
                return null;
            }
            if (waited == _childPid)
            {
                _exited = true;
                return DecodeWaitStatus(status);
            }
        }
    }

    public unsafe void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;

        lock (_fdLock)
        {
            if (_masterFd < 0 || _exited) return;

            fixed (byte* ptr = data)
            {
                var offset = 0;
                while (offset < data.Length)
                {
                    var n = NativeWrite(_masterFd, ptr + offset, (nuint)(data.Length - offset));
                    if (n < 0)
                    {
                        var err = Marshal.GetLastPInvokeError();
                        if (err == EINTR) continue;
                        break;
                    }
                    if (n == 0) break;
                    offset += (int)n;
                }
            }
        }
    }

    public void Resize(int cols, int rows)
    {
        lock (_fdLock)
        {
            if (_masterFd < 0 || _exited) return;

            var ws = new WinSize
            {
                ws_row = (ushort)rows,
                ws_col = (ushort)cols,
                ws_xpixel = 0,
                ws_ypixel = 0
            };
            NativeIoctlWinSize(_masterFd, TIOCSWINSZ, ref ws);
            NativeKill(-_childPid, SIGWINCH);
        }
    }

    public void Kill()
    {
        if (!_exited)
        {
            NativeKill(-_childPid, SIGTERM);
            NativeKill(_childPid, SIGTERM);

            // Give the shell a brief window to exit cleanly, then force SIGKILL on the whole process group
            for (var i = 0; i < 5 && !_exited; i++)
            {
                if (NativeWaitPid(_childPid, out _, WNOHANG) == _childPid)
                {
                    _exited = true;
                    break;
                }
                Thread.Sleep(10);
            }

            if (!_exited)
            {
                NativeKill(-_childPid, SIGKILL);
                NativeKill(_childPid, SIGKILL);
            }
        }

        _stopRequested = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Kill();
    }

    private void CloseMasterFd()
    {
        int fdToClose;
        lock (_fdLock)
        {
            fdToClose = _masterFd;
            _masterFd = -1;
        }
        if (fdToClose >= 0)
        {
            NativeClose(fdToClose);
        }
    }

    private static int DecodeWaitStatus(int status)
    {
        var sig = status & 0x7f;
        if (sig == 0)
        {
            return (status >> 8) & 0xff;
        }
        return 128 + sig;
    }

    private static void CheckPosixRc(int rc, string op)
    {
        if (rc != 0)
        {
            throw new BridgeException(500, $"{op} failed (rc={rc}).");
        }
    }

    private static List<string> BuildEnvironment(
        IReadOnlyDictionary<string, string> overrides,
        IReadOnlyCollection<string> removals)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string val)
            {
                map[key] = val;
            }
        }
        foreach (var rem in removals)
        {
            map.Remove(rem);
        }
        foreach (var (k, v) in overrides)
        {
            map[k] = v;
        }

        var list = new List<string>(map.Count);
        foreach (var (k, v) in map)
        {
            list.Add($"{k}={v}");
        }
        return list;
    }
}

/// <summary>
/// Non-Linux fallback using redirected stdio pipes (Linux always uses <see cref="LinuxPtyProcess"/>).
/// </summary>
internal sealed class PipeSessionProcess : ISessionProcess
{
    private readonly Process _process;

    private PipeSessionProcess(Process process)
    {
        _process = process;
    }

    public static PipeSessionProcess Start(
        string command,
        string cwd,
        IReadOnlyDictionary<string, string> envOverrides,
        IReadOnlyCollection<string> envRemovals)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-lc");
        psi.ArgumentList.Add(command);

        foreach (var rem in envRemovals) psi.Environment.Remove(rem);
        foreach (var (k, v) in envOverrides) psi.Environment[k] = v;

        var proc = Process.Start(psi) ?? throw new BridgeException(500, "Failed to start shell process.");
        return new PipeSessionProcess(proc);
    }

    public void StartReading(Action<string> onOutput, Action<int?> onExit)
    {
        var stdoutTask = Task.Run(() => PumpStreamAsync(_process.StandardOutput.BaseStream, onOutput));
        var stderrTask = Task.Run(() => PumpStreamAsync(_process.StandardError.BaseStream, onOutput));

        _ = Task.Run(async () =>
        {
            try
            {
                await _process.WaitForExitAsync();
                await Task.WhenAll(stdoutTask, stderrTask);
            }
            catch
            {
                // Ignore process wait race on kill
            }
            finally
            {
                int? code = null;
                try { if (_process.HasExited) code = _process.ExitCode; } catch { /* ignore */ }
                onExit(code);
            }
        });
    }

    private static async Task PumpStreamAsync(Stream stream, Action<string> onOutput)
    {
        var buf = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuf = new char[4096];

        try
        {
            int read;
            while ((read = await stream.ReadAsync(buf.AsMemory(0, buf.Length))) > 0)
            {
                var chars = decoder.GetChars(buf, 0, read, charBuf, 0, flush: false);
                if (chars > 0) onOutput(new string(charBuf, 0, chars));
            }
        }
        catch
        {
            // Stream closed on process exit
        }
    }

    public unsafe void Write(ReadOnlySpan<byte> data)
    {
        try
        {
            _process.StandardInput.BaseStream.Write(data);
            _process.StandardInput.BaseStream.Flush();
        }
        catch
        {
            // Ignore if process exited concurrently
        }
    }

    public void Resize(int cols, int rows) { }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore if already exited
        }
    }

    public void Dispose()
    {
        Kill();
        try { _process.Dispose(); } catch { /* ignore */ }
    }
}
