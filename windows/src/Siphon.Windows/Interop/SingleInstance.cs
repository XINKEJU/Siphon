using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// 单实例：本地命名 Mutex 判定首个实例，后续启动通过命名管道把原始命令行转交给已运行的实例。
/// 管道名按当前用户 SID 隔离，避免多用户同时登录时互相串话。
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly string _pipeName;
    private readonly Mutex? _mutex;
    private readonly bool _isFirstInstance;
    private bool _disposed;

    public SingleInstance()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var suffix = string.Concat(sid.Where(char.IsLetterOrDigit));

        // 数据目录也参与单实例标识：SIPHON_DATA_DIR 指向独立目录时（测试/便携部署）
        // 两个实例不会互相转交命令行，也不会争抢同一个任务文件。
        var rootKey = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(SiphonPaths.Root)))[..12].ToLowerInvariant();
        var identity = suffix + "." + rootKey;

        _pipeName = "Siphon.Instance." + identity;
        _mutex = new Mutex(initiallyOwned: true, @"Local\Siphon.SingleInstance." + identity,
            out _isFirstInstance);
    }

    public bool IsFirstInstance => _isFirstInstance;

    public event Action<string[]>? ArgumentsReceived;

    /// <summary>启动管道监听；只在首个实例里调用。</summary>
    public void StartListening()
    {
        _ = Task.Run(ListenLoopAsync);
    }

    /// <summary>把命令行转交给已运行的实例；失败说明对方还在初始化，调用方可重试次数已内置。</summary>
    public bool TryForward(string[] args)
    {
        var payload = JsonSerializer.Serialize(args);

        for (var attempt = 0; attempt < 15 && !_disposed; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
                client.Connect(400);
                using var writer = new StreamWriter(client, new UTF8Encoding(false));
                writer.Write(payload);
                writer.Flush();
                return true;
            }
            catch
            {
                Thread.Sleep(150);
            }
        }

        return false;
    }

    private async Task ListenLoopAsync()
    {
        while (!_disposed)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync();
                using var reader = new StreamReader(server, Encoding.UTF8);
                var payload = await reader.ReadToEndAsync();
                if (string.IsNullOrWhiteSpace(payload))
                {
                    continue;
                }

                var args = JsonSerializer.Deserialize<string[]>(payload);

                // 空参数也要通知：用户双击桌面图标时命令行是空的，但首个实例可能
                // 已经「关闭到托盘」——这时必须把窗口拉回来，否则双击看起来毫无反应。
                ArgumentsReceived?.Invoke(args ?? Array.Empty<string>());
            }
            catch
            {
                if (_disposed)
                {
                    return;
                }

                await Task.Delay(200);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            _mutex?.Dispose();
        }
        catch
        {
            // 忽略释放异常。
        }
    }
}