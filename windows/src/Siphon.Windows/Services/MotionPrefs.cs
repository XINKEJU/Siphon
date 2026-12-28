using Windows.UI.ViewManagement;

namespace Siphon.Windows.Services;

/// <summary>
/// M13：遵循系统动画设置（MDM theme.rs 口径）。Windows 的「在 Windows 中显示动画」
/// 关闭时，WinUI 框架级过渡（ContentDialog / ListView 等）会自动停用；
/// 这里提供同一信号的程序化读取，供自绘动效（将来新增的过渡 / 缩放动画）统一守卫，
/// 以及设置页展示系统状态。
/// </summary>
internal static class MotionPrefs
{
    /// <summary>系统「显示动画」是否开启；读取失败按开启处理（避免误关动效）。</summary>
    public static bool SystemAnimationsEnabled
    {
        get
        {
            try
            {
                return new UISettings().AnimationsEnabled;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>自绘动画是否允许：系统开启动画才动。</summary>
    public static bool AllowAnimations => SystemAnimationsEnabled;
}
