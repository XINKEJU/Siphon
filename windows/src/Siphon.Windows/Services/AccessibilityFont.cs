using Siphon.Core;
using Windows.UI.ViewManagement;

namespace Siphon.Windows.Services;

/// <summary>
/// E10：动态字号（无障碍）。提供两种模式：
/// 1) 跟随系统：读取 Windows「设置 → 辅助功能 → 文本大小」的 TextScaleFactor，
///    并订阅 UISettings.TextScaleFactorChanged 实时跟随；
/// 2) 独立微调：应用内滑杆覆盖值。
/// 两者都会与界面缩放（UiScale）相乘后交给 ThemeManager.ApplyScale 生效。
///
/// 选择结果保存在 config.json 的 SiphonConfig 字段中（与 Core 配置同一份文件）。
/// 早期版本用 ApplicationData.LocalSettings，但 MSI 是未打包应用，该 API 会
/// 抛异常并被 catch 吞掉，导致设置不落盘、重启又回到跟随系统；这里改为 JSON 持久化。
/// 默认 FollowSystem = false，恢复 v0.6.4 引入本功能前的字号行为。
/// </summary>
internal static class AccessibilityFont
{
    private static UISettings? _settings;
    private static bool _hooked;

    /// <summary>系统文本缩放系数（1.0 = 100%）。取不到系统值时为 1.0。</summary>
    public static double SystemTextScale { get; private set; } = 1.0;

    /// <summary>是否跟随系统文本缩放。默认关闭（恢复 v0.6.4 行为）。</summary>
    public static bool FollowSystem { get; set; } = false;

    /// <summary>独立微调系数（仅 FollowSystem = false 时生效），1.0–2.0。</summary>
    public static double OverrideScale { get; set; } = 1.0;

    /// <summary>系统文本大小变化或设置变化后触发，订阅方需自行封送到 UI 线程。</summary>
    public static event Action? Changed;

    /// <summary>生效系数：跟随系统取 SystemTextScale，否则取 OverrideScale。</summary>
    public static double EffectiveScale =>
        Math.Clamp(FollowSystem ? SystemTextScale : OverrideScale, 1.0, 2.0);

    /// <summary>组合缩放：界面缩放 × 动态字号，收敛到 1.0–2.0。主窗口与设置窗口统一走这里。</summary>
    public static double Combine(double uiScale) =>
        Math.Clamp(uiScale * EffectiveScale, 1.0, 2.0);

    /// <summary>启动时从 config.json 读取选择，并刷新系统当前文本缩放。</summary>
    public static void Load()
    {
        var config = SiphonConfig.Load();
        FollowSystem = config.FollowSystemTextScale;
        OverrideScale = Math.Clamp(config.OverrideTextScale, 1.0, 2.0);
        RefreshSystemScale();
    }

    /// <summary>
    /// 把当前选择写回配置对象（调用方随后 Config.Save() 即落盘到 config.json）。
    /// 显式触发 Changed，让主窗口按新组合缩放立即重应用。
    /// </summary>
    public static void SaveTo(SiphonConfig config)
    {
        config.FollowSystemTextScale = FollowSystem;
        config.OverrideTextScale = OverrideScale;
        Changed?.Invoke();
    }

    /// <summary>刷新系统文本缩放；首次调用会注册 UISettings 变更回调。</summary>
    public static void RefreshSystemScale()
    {
        try
        {
            _settings ??= new UISettings();
            SystemTextScale = Math.Clamp((double)_settings.TextScaleFactor, 1.0, 2.25);

            if (!_hooked)
            {
                _hooked = true;
                _settings.TextScaleFactorChanged += (_, _) =>
                {
                    SystemTextScale = Math.Clamp((double)_settings.TextScaleFactor, 1.0, 2.25);
                    Changed?.Invoke();
                };
            }
        }
        catch
        {
            // 旧系统没有 UISettings.TextScaleFactor 时保持 1.0，仅提供应用内微调。
        }
    }
}
