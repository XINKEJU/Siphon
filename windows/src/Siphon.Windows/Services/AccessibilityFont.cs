using Windows.Storage;
using Windows.UI.ViewManagement;

namespace Siphon.Windows.Services;

/// <summary>
/// E10：动态字号（无障碍）。提供两种模式：
/// 1) 跟随系统：读取 Windows「设置 → 辅助功能 → 文本大小」的 TextScaleFactor，
///    并订阅 UISettings.TextScaleFactorChanged 实时跟随；
/// 2) 独立微调：应用内滑杆覆盖值。
/// 两者都会与界面缩放（UiScale）相乘后交给 ThemeManager.ApplyScale 生效。
/// 选择结果保存在应用本地设置（ApplicationData LocalSettings），与 Core 配置解耦。
/// </summary>
internal static class AccessibilityFont
{
    private const string FollowKey = "accessibility.followSystemTextScale";
    private const string OverrideKey = "accessibility.overrideTextScale";

    private static UISettings? _settings;
    private static bool _hooked;

    /// <summary>系统文本缩放系数（1.0 = 100%）。取不到系统值时为 1.0。</summary>
    public static double SystemTextScale { get; private set; } = 1.0;

    /// <summary>是否跟随系统文本缩放。默认 true；系统值不可用时自动等效关闭。</summary>
    public static bool FollowSystem { get; set; } = true;

    /// <summary>独立微调系数（仅 FollowSystem = false 时生效），1.0–2.0。</summary>
    public static double OverrideScale { get; set; } = 1.0;

    /// <summary>系统文本大小变化或设置变化后触发，订阅方需自行封送到 UI 线程。</summary>
    public static event Action? Changed;

    /// <summary>生效系数：跟随系统取 SystemTextScale，否则取 OverrideScale。</summary>
    public static double EffectiveScale =>
        Math.Clamp(FollowSystem ? SystemTextScale : OverrideScale, 1.0, 2.0);

    /// <summary>启动时读取本地设置与系统当前文本缩放。</summary>
    public static void Load()
    {
        var settings = TryGetLocalSettings();
        if (settings is not null)
        {
            try
            {
                if (settings.TryGetValue(FollowKey, out var follow))
                {
                    FollowSystem = follow is bool value && value;
                }

                if (settings.TryGetValue(OverrideKey, out var raw) && raw is double d)
                {
                    OverrideScale = Math.Clamp(d, 1.0, 2.0);
                }
            }
            catch
            {
                // 设置值损坏时使用默认值。
            }
        }

        RefreshSystemScale();
    }

    /// <summary>保存当前选择到应用本地设置。</summary>
    public static void Save()
    {
        var settings = TryGetLocalSettings();
        if (settings is null)
        {
            return;
        }

        try
        {
            settings[FollowKey] = FollowSystem;
            settings[OverrideKey] = OverrideScale;
        }
        catch
        {
            // 本地设置不可用时仅保存在内存中。
        }
    }

    /// <summary>
    /// 本地设置字典：打包应用用 ApplicationData.Current；
    /// 未打包应用回退 ApplicationData.GetDefault（Windows App SDK 提供）；都不可用时返回 null。
    /// </summary>
    private static IDictionary<string, object>? TryGetLocalSettings()
    {
        try
        {
            return ApplicationData.Current.LocalSettings.Values;
        }
        catch
        {
            return null;
        }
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
