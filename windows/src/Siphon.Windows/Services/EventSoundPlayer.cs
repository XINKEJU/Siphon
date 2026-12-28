using System.Diagnostics;
using System.Runtime.InteropServices;
using Siphon.Windows.Interop;
using Siphon.Core;

namespace Siphon.Windows.Services;

/// <summary>
/// C9：四套事件音效（complete / error / queueDone / appStart）。
/// 配置了 .wav 且开启 EventSoundsEnabled 时用 winmm PlaySound 播放
/// （WinUI 3 下 System.Media.SoundPlayer 不可用，直接走 winmm）；
/// 否则回退到可区分的 MessageBeep：complete=MB_OK、error=MB_ICONHAND、
/// queueDone=MB_ICONASTERISK、appStart=MB_ICONINFORMATION。
/// </summary>
public static class EventSoundPlayer
{
    public const string CompleteKey = "complete";
    public const string ErrorKey = "error";
    public const string QueueDoneKey = "queueDone";
    public const string AppStartKey = "appStart";

    /// <summary>全部事件键，供 Options 界面按序枚举。</summary>
    public static readonly IReadOnlyList<string> Keys =
        new[] { CompleteKey, ErrorKey, QueueDoneKey, AppStartKey };

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONHAND = 0x00000010;
    private const uint MB_ICONASTERISK = 0x00000040;
    private const uint MB_ICONINFORMATION = 0x00000040;

    private const uint SND_SYNC = 0x0000;
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_FILENAME = 0x20000;

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySound(string? soundName, IntPtr moduleHandle, uint flags);

    /// <summary>事件 → 回退 MessageBeep 类型（可区分四种事件）。</summary>
    private static uint FallbackBeep(string key) => key switch
    {
        ErrorKey => MB_ICONHAND,
        QueueDoneKey => MB_ICONASTERISK,
        AppStartKey => MB_ICONINFORMATION,
        _ => MB_OK
    };

    /// <summary>事件 → 用户可见名称，用于日志、Options 标签与提示。</summary>
    public static string DisplayName(string key) => key switch
    {
        CompleteKey => L10n.T("任务完成"),
        ErrorKey => L10n.T("任务失败"),
        QueueDoneKey => L10n.T("全部队列完成"),
        AppStartKey => L10n.T("应用启动"),
        _ => key
    };

    /// <summary>
    /// 播放指定事件音效。sounds 是 config.EventSounds；enabled 是 config.EventSoundsEnabled；
    /// disabled 是 config.EventSoundsDisabled（D9 逐事件关闭列表）。
    /// 路径为空 / 文件不存在 / 未启用 / 事件被单独关闭时回退 MessageBeep；播放失败同样回退，不静默吞掉事件。
    /// </summary>
    public static void Play(string key, IReadOnlyDictionary<string, string> sounds, bool enabled,
        IReadOnlyCollection<string>? disabled = null)
    {
        // D9：事件被逐事件关闭时不播 .wav——与总开关关闭一致，回退可区分的系统提示音。
        var eventEnabled = enabled && (disabled is null || !disabled.Contains(key, StringComparer.OrdinalIgnoreCase));
        var path = eventEnabled
            && sounds.TryGetValue(key, out var configured)
            && !string.IsNullOrWhiteSpace(configured)
            && File.Exists(configured)
                ? configured
                : null;

        if (path is null)
        {
            Beep(FallbackBeep(key));
            return;
        }

        try
        {
            if (!PlaySound(path, IntPtr.Zero, SND_FILENAME | SND_ASYNC))
            {
                Beep(FallbackBeep(key));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(L10n.T("事件音效播放失败（{0}：{1}）：{2}", DisplayName(key), path, ex.Message));
            Beep(FallbackBeep(key));
        }
    }

    /// <summary>
    /// 测试播放：忽略 EventSoundsEnabled，供 Options 验证 .wav。
    /// 返回给界面展示的结果说明；失败时同样回退系统提示音。
    /// </summary>
    public static string Test(string key, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Beep(FallbackBeep(key));
            return L10n.T("未配置有效 .wav 路径，已播放系统提示音");
        }

        try
        {
            if (PlaySound(path, IntPtr.Zero, SND_FILENAME | SND_SYNC))
            {
                return L10n.T("已播放 {0}", Path.GetFileName(path));
            }

            Beep(FallbackBeep(key));
            return L10n.T("播放失败（winmm 返回 false），已回退系统提示音");
        }
        catch (Exception ex)
        {
            Debug.WriteLine(L10n.T("事件音效测试失败（{0}：{1}）：{2}", DisplayName(key), path, ex.Message));
            Beep(FallbackBeep(key));
            return L10n.T("播放失败：{0}（已回退系统提示音）", ex.Message);
        }
    }

    private static void Beep(uint type)
    {
        try
        {
            SystemIntegration.MessageBeep(type);
        }
        catch
        {
            // 无音频设备时忽略。
        }
    }
}
