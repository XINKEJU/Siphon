using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Siphon.Windows.Controls;

/// <summary>
/// 对齐 macOS 的 <c>ChipFlow(Layout)</c>：按行流式排布标签，每个标签保持自身宽度。
/// Grid / ItemsWrapGrid 会把所有格子拉成同一宽度，长扩展名（APPIMAGE、SAFETENSORS）
/// 会在标签内部被拆行，所以这里自己量、自己排。
/// </summary>
public sealed class ChipFlowPanel : Panel
{
    public double SpacingX { get; set; } = 6;

    public double SpacingY { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : availableSize.Width;
        double x = 0, y = 0, lineHeight = 0, widest = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > maxWidth)
            {
                x = 0;
                y += lineHeight + SpacingY;
                lineHeight = 0;
            }

            x += size.Width + SpacingX;
            widest = Math.Max(widest, x);
            lineHeight = Math.Max(lineHeight, size.Height);
        }

        var width = double.IsInfinity(maxWidth) ? widest : maxWidth;
        return new Size(width, y + lineHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineHeight = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > finalSize.Width)
            {
                x = 0;
                y += lineHeight + SpacingY;
                lineHeight = 0;
            }

            child.Arrange(new Rect(x, y, size.Width, size.Height));
            x += size.Width + SpacingX;
            lineHeight = Math.Max(lineHeight, size.Height);
        }

        return finalSize;
    }
}
