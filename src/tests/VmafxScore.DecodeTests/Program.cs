using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class Program
{
    private const int InjectedFailureExitCode = 73;
    private const int HangExitCode = 74;
    private const uint JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private static readonly object LogLock = new();
    private static Process? _forwardedFfmpeg;
    private static CancellationTokenSource? _shutdown;

    private static async Task<int> Main()
    {
        try
        {
            return await RunAsync(Environment.GetCommandLineArgs().Skip(1).ToArray());
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"decode proxy error: {ex}");
            return 70;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        string realFfmpeg = RequiredEnvironment("VMAFX_PROXY_REAL_FFMPEG");
        string? fault = Environment.GetEnvironmentVariable("VMAFX_PROXY_FAULT");
        int frameBytes = ParsePositiveInt("VMAFX_PROXY_FRAME_BYTES", 0);
        string candidate = DetectCandidate(args);
        bool hardware = candidate is "qsv" or "d3d11va";
        string input = FindInput(args);
        long injectedBytes = fault?.ToLowerInvariant() switch
        {
            "mid-frames" or "paired-truncate" when hardware =>
                (long)frameBytes * ParsePositiveInt("VMAFX_PROXY_COMPLETE_FRAMES", 3),
            "partial-frame" when hardware => (long)frameBytes + Math.Max(1, frameBytes / 2),
            _ => 0
        };

        WriteTrace(new
        {
            @event = "start",
            time = DateTimeOffset.UtcNow,
            candidate,
            hardware,
            fault = hardware ? fault : null,
            injectedBytes,
            input,
            args
        });

        // Fault injection is deliberately limited to hardware candidates. The
        // software route always exercises the supplied real FFmpeg executable.
        if (hardware && !string.IsNullOrWhiteSpace(fault))
        {
            int injectedExitCode = await InjectFaultAsync(fault, frameBytes);
            WriteTrace(new { @event = "exit", candidate, hardware, fault, injectedBytes, input, exitCode = injectedExitCode });
            return injectedExitCode;
        }

        int ffmpegExitCode = await ForwardToFfmpegAsync(realFfmpeg, args);
        WriteTrace(new { @event = "exit", candidate, hardware, fault = (string?)null, injectedBytes = 0, input, exitCode = ffmpegExitCode });
        return ffmpegExitCode;
    }

    private static string DetectCandidate(IReadOnlyList<string> args)
    {
        string? candidate = null;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].Equals("-hwaccel", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                string value = args[++i];
                if (value.Equals("qsv", StringComparison.OrdinalIgnoreCase)) candidate = "qsv";
                else if (value.Equals("d3d11va", StringComparison.OrdinalIgnoreCase)) candidate = "d3d11va";
            }
            else if (args[i].Equals("-init_hw_device", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                string value = args[++i];
                if (value.StartsWith("qsv=", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("qsv:", StringComparison.OrdinalIgnoreCase)) candidate = "qsv";
                else if (value.StartsWith("d3d11va=", StringComparison.OrdinalIgnoreCase) ||
                         value.StartsWith("d3d11va:", StringComparison.OrdinalIgnoreCase)) candidate = "d3d11va";
            }
        }
        return candidate ?? "pipe";
    }

    private static string FindInput(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++)
            if (args[i].Equals("-i", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return string.Empty;
    }

    private static async Task<int> InjectFaultAsync(string fault, int frameBytes)
    {
        switch (fault.ToLowerInvariant())
        {
            case "first-frame":
                await Console.Error.WriteLineAsync("injected hardware failure before first frame");
                return InjectedFailureExitCode;

            case "mid-frames":
                RequireFrameSize(frameBytes);
                await WriteSyntheticBytesAsync((long)frameBytes * ParsePositiveInt("VMAFX_PROXY_COMPLETE_FRAMES", 3));
                await Console.Error.WriteLineAsync("injected hardware failure after complete frames");
                return InjectedFailureExitCode;

            case "partial-frame":
                RequireFrameSize(frameBytes);
                long partialBytes = (long)frameBytes + Math.Max(1, frameBytes / 2);
                await WriteSyntheticBytesAsync(partialBytes);
                await Console.Error.WriteLineAsync("injected hardware failure in a partial frame");
                return InjectedFailureExitCode;

            case "paired-truncate":
                RequireFrameSize(frameBytes);
                // Both input processes emit the same number of complete frames,
                // then fail. Matching lengths must not turn this into success.
                await WriteSyntheticBytesAsync((long)frameBytes * ParsePositiveInt("VMAFX_PROXY_COMPLETE_FRAMES", 3));
                await Console.Error.WriteLineAsync("injected paired equal-length truncation");
                return InjectedFailureExitCode;

            case "stderr-flood":
                await WriteStderrFloodAsync(ParsePositiveInt("VMAFX_PROXY_STDERR_BYTES", 4 * 1024 * 1024));
                await Console.Error.WriteLineAsync("injected hardware failure after stderr flood");
                return InjectedFailureExitCode;

            case "hang":
                await Console.Error.WriteLineAsync("injected hardware decoder hang");
                _shutdown = new CancellationTokenSource();
                Console.CancelKeyPress += OnCancelKeyPress;
                try
                {
                    int hangMs = ParsePositiveInt("VMAFX_PROXY_HANG_MS", 120_000);
                    CancellationToken token = _shutdown.Token;
                    await Task.Delay(hangMs, token);
                    return HangExitCode;
                }
                catch (OperationCanceledException)
                {
                    return 130;
                }
                finally
                {
                    Console.CancelKeyPress -= OnCancelKeyPress;
                    _shutdown?.Dispose();
                    _shutdown = null;
                }

            default:
                throw new InvalidOperationException($"unsupported VMAFX_PROXY_FAULT '{fault}'");
        }
    }

    private static async Task<int> ForwardToFfmpegAsync(string ffmpeg, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException("failed to start real FFmpeg");
        _forwardedFfmpeg = process;
        using SafeJobHandle? job = TryAssignKillOnCloseJob(process);

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += OnCancelKeyPress;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        Task copyStdout = CopyToParentAsync(process.StandardOutput.BaseStream, Console.OpenStandardOutput(), stop.Token);
        Task copyStderr = CopyToParentAsync(process.StandardError.BaseStream, Console.OpenStandardError(), stop.Token);
        Task waitForExit = process.WaitForExitAsync();

        try
        {
            Task firstCompleted = await Task.WhenAny(copyStdout, copyStderr, waitForExit);
            if (copyStdout.IsFaulted || copyStderr.IsFaulted)
                await firstCompleted;
            await Task.WhenAll(copyStdout, copyStderr, waitForExit);
            return process.ExitCode;
        }
        catch
        {
            stop.Cancel();
            TryKillTree(process);
            try { await process.WaitForExitAsync(); } catch { /* already gone */ }
            try { await Task.WhenAll(copyStdout, copyStderr); } catch { /* broken parent pipe */ }
            throw;
        }
        finally
        {
            _forwardedFfmpeg = null;
            Console.CancelKeyPress -= OnCancelKeyPress;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        }
    }

    private static async Task CopyToParentAsync(Stream source, Stream destination, CancellationToken token)
    {
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            int count = await source.ReadAsync(buffer, token);
            if (count == 0) return;
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
            await destination.FlushAsync(token);
        }
    }

    private static async Task WriteSyntheticBytesAsync(long count)
    {
        Stream stdout = Console.OpenStandardOutput();
        byte[] buffer = new byte[64 * 1024];
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] = (byte)((i * 73 + 29) & 0xff);
        while (count > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, count);
            await stdout.WriteAsync(buffer.AsMemory(0, chunk));
            count -= chunk;
        }
        await stdout.FlushAsync();
    }

    private static async Task WriteStderrFloodAsync(int byteCount)
    {
        Stream stderr = Console.OpenStandardError();
        byte[] buffer = Enumerable.Repeat((byte)'E', 16 * 1024).ToArray();
        while (byteCount > 0)
        {
            int chunk = Math.Min(byteCount, buffer.Length);
            await stderr.WriteAsync(buffer.AsMemory(0, chunk));
            byteCount -= chunk;
        }
        await stderr.FlushAsync();
    }

    private static void RequireFrameSize(int frameBytes)
    {
        if (frameBytes <= 0)
            throw new InvalidOperationException("VMAFX_PROXY_FRAME_BYTES must be set for this fault");
    }

    private static int ParsePositiveInt(string name, int fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        if (!int.TryParse(value, out int parsed) || parsed <= 0)
            throw new InvalidOperationException($"{name} must be a positive integer");
        return parsed;
    }

    private static string RequiredEnvironment(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{name} is required");
        return value;
    }

    private static void WriteTrace(object entry)
    {
        string? path = Environment.GetEnvironmentVariable("VMAFX_PROXY_TRACE");
        if (string.IsNullOrWhiteSpace(path)) return;
        string line = JsonSerializer.Serialize(entry) + Environment.NewLine;
        lock (LogLock)
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            writer.Write(line);
        }
    }

    private static void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        _shutdown?.Cancel();
        if (_forwardedFfmpeg is not null) TryKillTree(_forwardedFfmpeg);
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        if (_forwardedFfmpeg is not null) TryKillTree(_forwardedFfmpeg);
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static SafeJobHandle? TryAssignKillOnCloseJob(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        SafeJobHandle job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); return null; }

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };
        int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, buffer, (uint)size) ||
                !AssignProcessToJobObject(job, process.Handle))
            {
                job.Dispose();
                return null;
            }
            return job;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private sealed class SafeJobHandle : SafeHandle
    {
        public SafeJobHandle() : base(IntPtr.Zero, ownsHandle: true) { }
        public override bool IsInvalid => handle == IntPtr.Zero || handle == new IntPtr(-1);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobHandle CreateJobObject(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobHandle job, uint informationClass, IntPtr information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
