using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>一次外部进程执行的完整结果。</summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool JobKilled);

/// <summary>
/// B17+B1：通用外部进程执行器。
/// - stdout/stderr 全程异步泵读，避免管道缓冲区写满导致子进程死锁；
/// - 超时或取消时 Kill 整个进程树；
/// - Windows Job Object（JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE）：进程被分配进作业后，
///   Dispose（甚至宿主直接崩溃退出）时内核会回收整棵子进程树——补上 B1 缺失的兜底回收；
/// - 退出码与两路输出完整收集，不做任何伪造成功。
/// </summary>
public sealed class ProcessRunner : IDisposable
{
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const long MaxCapturedChars = 256 * 1024;

    private IntPtr _jobHandle;
    private bool _disposed;

    public ProcessRunner(bool useJobObject = true)
    {
        if (useJobObject && OperatingSystem.IsWindows())
        {
            _jobHandle = TryCreateKillOnCloseJob();
        }
    }

    /// <summary>Job Object 是否真正创建成功（非 Windows 或创建失败时为 false，退化为普通 Kill）。</summary>
    public bool HasJobObject => _jobHandle != IntPtr.Zero;

    /// <summary>执行一个进程。timeout 到期或 cancellationToken 取消时整树 Kill。</summary>
    public async Task<ProcessResult> RunAsync(ProcessStartInfo startInfo, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException(L10n.T("无法启动进程：{0}", startInfo.FileName));
        }

        var jobKilled = false;
        if (_jobHandle != IntPtr.Zero && !AssignProcessToJobObject(_jobHandle, process.Handle))
        {
            // 分配失败（例如宿主自身在受限作业里）时退化为普通进程树 Kill。
            SiphonLog.Warn(L10n.T("AssignProcessToJobObject 失败，Job Object 兜底回收不可用"));
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var pumpOut = PumpAsync(process.StandardOutput, stdout);
        var pumpErr = PumpAsync(process.StandardError, stderr);

        // 超时与用户取消分别建源：TimedOut 只在超时触发时为 true。
        using var userLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var timeoutCts = new CancellationTokenSource();
        if (timeout is { } t && t > TimeSpan.Zero)
        {
            timeoutCts.CancelAfter(t);
        }

        using var killOnTimeout = timeoutCts.Token.Register(() => KillTree(process, ref jobKilled));
        using var killOnUserCancel = cancellationToken.Register(() => KillTree(process, ref jobKilled));

        try
        {
            await process.WaitForExitAsync(userLinked.Token).ConfigureAwait(false);
        }
        finally
        {
            // 进程退出后管道随即关闭，等待两路泵自然收尾，避免丢失最后一段输出。
            await Task.WhenAll(pumpOut, pumpErr).ConfigureAwait(false);
        }

        var timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
        return new ProcessResult(
            process.ExitCode,
            stdout.ToString(),
            stderr.ToString(),
            timedOut,
            jobKilled);
    }

    /// <summary>便捷入口：按 ArgumentList 严格拼接参数执行外部进程（不经 shell 字符串展开）。</summary>
    public static async Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments,
        TimeSpan? timeout = null, bool useJobObject = true, string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var runner = new ProcessRunner(useJobObject);
        return await runner.RunAsync(info, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>立即回收整棵子进程树（显式 Kill + Job Object 强制终止）。</summary>
    public void KillTree(Process process, ref bool jobKilled)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能刚好自行退出。
        }

        if (_jobHandle != IntPtr.Zero)
        {
            try
            {
                if (TerminateJobObject(_jobHandle, 0xC0000001u))
                {
                    jobKilled = true;
                }
            }
            catch
            {
                // 作业句柄可能已被 Dispose 关闭。
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var handle = _jobHandle;
        _jobHandle = IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE：关闭句柄即内核回收整棵进程树。
            CloseHandle(handle);
        }
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder sink)
    {
        try
        {
            var buffer = new char[1024];
            while (true)
            {
                var read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                lock (sink)
                {
                    if (sink.Length < MaxCapturedChars)
                    {
                        sink.Append(buffer, 0, read);
                    }
                }
            }
        }
        catch
        {
            // 进程被 Kill 时管道立即失效，读失败不影响已收集的输出。
        }
    }

    private static IntPtr TryCreateKillOnCloseJob()
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass,
                ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            CloseHandle(handle);
            return IntPtr.Zero;
        }

        return handle;
    }

    // ------------------------------------------------------------------
    // Win32 Job Object P/Invoke（仅 Windows 运行时路径会被触达）
    // ------------------------------------------------------------------

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob, int jobObjectInfoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

// MARK: - IFeatureService 服务

public sealed class ProcessRunService : IFeatureService
{
    public string Name => "proc-run";
    public string Description => L10n.T("运行外部进程（异步收集输出、超时整树回收、可选 Job Object 兜底）并返回退出码");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var file = FeatureResult.String(args, "file");
        if (string.IsNullOrWhiteSpace(file))
        {
            return FeatureResult.Fail(L10n.T("file 不能为空"));
        }

        var arguments = new List<string>();
        if (args.TryGetPropertyValue("args", out var arrayNode) && arrayNode is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item is not null)
                {
                    arguments.Add(item.GetValue<string>());
                }
            }
        }

        var timeoutSeconds = FeatureResult.Int(args, "timeoutSeconds", 0);
        var useJobObject = FeatureResult.Bool(args, "useJobObject", true);

        try
        {
            var result = await ProcessRunner.RunAsync(
                file,
                arguments,
                timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null,
                useJobObject,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return FeatureResult.Ok(node =>
            {
                node["exitCode"] = result.ExitCode;
                node["stdout"] = result.StdOut;
                node["stderr"] = result.StdErr;
                node["timedOut"] = result.TimedOut;
                node["jobKilled"] = result.JobKilled;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class ProcessEchoService : IFeatureService
{
    public const string EchoToken = "siphon-ok";

    public string Name => "proc-echo";
    public string Description => L10n.T("进程通道自测：cmd /c echo，验证输出收集与退出码");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var comspec = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var result = await ProcessRunner.RunAsync(
                comspec,
                new[] { "/c", "echo", EchoToken },
                TimeSpan.FromSeconds(30),
                useJobObject: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var contains = result.StdOut.Contains(EchoToken, StringComparison.Ordinal);
            if (result.ExitCode != 0 || !contains)
            {
                return FeatureResult.Fail(
                    L10n.T("自测失败：exitCode={0}，stdout={1}，stderr={2}", result.ExitCode, result.StdOut.Trim(), result.StdErr.Trim()));
            }

            return FeatureResult.Ok(node =>
            {
                node["exitCode"] = result.ExitCode;
                node["stdout"] = result.StdOut.Trim();
                node["timedOut"] = result.TimedOut;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
