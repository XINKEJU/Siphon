using Microsoft.UI.Xaml;
using Siphon.Core;
using Siphon.Windows.Interop;

namespace Siphon.Windows;

public partial class App : Application
{
    private Window? _window;
    private SingleInstance? _singleInstance;
    private UiWatchdog? _watchdog;

    /// <summary>当前主窗口引用；供设置页等跨窗口调用（如热键重注册）。</summary>
    public static MainWindow? Active { get; private set; }

    public App()
    {
        InitializeComponent();

        // C15：全局异常写入轮转日志，UI 线程异常尽量保活。
        UnhandledException += (_, e) =>
        {
            SiphonLog.Exception(L10n.T("UI 线程未处理异常"), e.Exception);
            // O11：崩溃报告 + 模块索引落 logs/crash/（UI 线程异常也记录，便于回溯）。
            CrashReporter.WriteReport(L10n.T("UI 线程未处理异常"), e.Exception);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                SiphonLog.Exception(L10n.T("AppDomain 未处理异常"), exception);
                // O11：崩溃报告 + 模块索引。
                CrashReporter.WriteReport(L10n.T("AppDomain 未处理异常"), exception);
            }
            else
            {
                SiphonLog.Error(L10n.T("AppDomain 未处理异常：{0}", e.ExceptionObject));
            }

            // O1：进程即将终止（IsTerminating）时写 minidump——同步、尽快、尽力，
            // 失败不抛。非终止通知（如被 UI handler 兜住后手动上抛）不写，避免噪音。
            if (e.IsTerminating)
            {
                MiniDumper.WriteDump(L10n.T("AppDomain 未处理异常（进程终止）"));
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            SiphonLog.Exception(L10n.T("未观察的任务异常"), e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        SiphonLog.Info(L10n.T("Siphon 启动 · 数据目录 {0}", SiphonPaths.Root));

        var rawArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();

        // 单实例：第二个进程把命令行转交给已运行的实例后立刻退出。
        _singleInstance = new SingleInstance();
        if (!_singleInstance.IsFirstInstance)
        {
            _singleInstance.TryForward(rawArgs);
            Environment.Exit(0);
            return;
        }

        _singleInstance.ArgumentsReceived += OnForwardedArguments;
        _singleInstance.StartListening();

        // 注册 siphon:// 控制链接（幂等，失败不影响启动）。
        UrlSchemeRegistrar.EnsureRegistered();

        // 浏览器接管：注册原生网关注册表项 + 同步可加载的扩展目录（幂等，失败不影响启动）。
        // 与 macOS 的 NativeMessagingHostInstaller.repairIfNeeded 对齐：装完桌面端即可接管，
        // 不再依赖 MSI 的 NATIVE_MESSAGING 开关或手动跑 register-native-messaging.ps1。
        _ = Task.Run(() =>
        {
            NativeMessagingRegistrar.EnsureRegistered();
            BrowserExtensionInstaller.Prepare();
        });

        // 任务栏 Jump List 需要显式的 AppUserModelID，必须在窗口创建前设置。
        JumpList.SetAppId();

        // 14 列表头的共享列宽状态：先放进应用资源，窗口解析 StaticResource 时即可取到。
        Resources["Columns"] = new Models.ColumnLayout();

        var window = new MainWindow();
        _window = window;
        Active = window;

        // C15：UI 心跳 + 后台冻结监控；日志与诊断报告落在 logs 目录。
        _watchdog = new UiWatchdog(window.DispatcherQueue);

        window.Activate();

        // 0.6.0：启动更新检查，6 小时节流；无源或失败时完全静默。
        _ = Task.Run(async () =>
        {
            var config = SiphonConfig.Load();
            var found = await new UpdateChecker().CheckOnLaunchAsync(config.UpdateAutoCheckEnabled)
                .ConfigureAwait(false);
            if (found)
            {
                SiphonLog.Info(L10n.T("启动更新检查发现新版本，可在设置 → 关于中查看"));
            }
        });

        var request = LaunchRequest.Parse(rawArgs);
        window.ApplyLaunchRequest(request, initial: true);

        // 生成 Jump List 会访问磁盘和 COM，放到后台线程避免拖慢启动；
        // 退出类请求不再启动后台任务，避免与进程关闭竞争。
        if (!request.Quit)
        {
            Task.Run(JumpList.Apply);
        }
    }

    private void OnForwardedArguments(string[] args)
    {
        if (_window is not MainWindow window)
        {
            return;
        }

        window.DispatcherQueue.TryEnqueue(() =>
        {
            // 先无条件把窗口拉回前台：关闭按钮只是「收起到托盘」，窗口此时是隐藏的，
            // 用户双击桌面图标若只处理参数、不恢复窗口，表现就是「点了没反应」。
            window.BringToFront();

            if (args.Length == 0)
            {
                return;
            }

            window.ApplyLaunchRequest(LaunchRequest.Parse(args), initial: false);
        });
    }
}