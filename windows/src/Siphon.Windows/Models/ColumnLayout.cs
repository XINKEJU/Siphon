using System.ComponentModel;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Siphon.Core;

namespace Siphon.Windows.Models;

/// <summary>
/// 18 列的共享列宽与显隐状态。声明在 App.xaml 的全局资源里，
/// 表头与每个数据行的 ColumnDefinition 都绑定到同一份实例，拖动表头即可同步所有行。
/// 状态持久化到 %LOCALAPPDATA%\Siphon\ui-state.json。
/// </summary>
public sealed class ColumnLayout : INotifyPropertyChanged
{
    public const int ColumnCount = 18;

    private const double MinWidth = 56;
    private const double ColumnSpacing = 8;
    private const double HorizontalPadding = 28;

    private static readonly double[] DefaultWidths =
        // 0-13：原有列；14-17：A2 对齐 MDM 追加的 序号/下载用时/平均速度/种子数。
        { 250, 90, 90, 110, 90, 100, 130, 130, 130, 200, 70, 90, 100, 200, 64, 110, 110, 80 };

    private readonly double[] _widths = (double[])DefaultWidths.Clone();
    private readonly double[] _remembered = (double[])DefaultWidths.Clone();
    private readonly bool[] _visible = Enumerable.Repeat(true, ColumnCount).ToArray();
    private int[] _order = Enumerable.Range(0, ColumnCount).ToArray();
    private readonly int[] _positionOf = Enumerable.Range(0, ColumnCount).ToArray();
    /// <summary>A2/A3：每列过滤文本（逻辑列索引 → 过滤串），随 ui-state.json 持久化。</summary>
    private readonly string[] _filters = new string[ColumnCount];

    public ColumnLayout()
    {
        Load();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int SortColumn { get; private set; } = -1;
    public bool SortDescending { get; private set; }

    public double TotalWidth =>
        _widths.Where((_, index) => _visible[index]).Sum()
        + ColumnSpacing * (ColumnCount - 1)
        + HorizontalPadding;

    public GridLength Width0 => WidthAt(0);
    public GridLength Width1 => WidthAt(1);
    public GridLength Width2 => WidthAt(2);
    public GridLength Width3 => WidthAt(3);
    public GridLength Width4 => WidthAt(4);
    public GridLength Width5 => WidthAt(5);
    public GridLength Width6 => WidthAt(6);
    public GridLength Width7 => WidthAt(7);
    public GridLength Width8 => WidthAt(8);
    public GridLength Width9 => WidthAt(9);
    public GridLength Width10 => WidthAt(10);
    public GridLength Width11 => WidthAt(11);
    public GridLength Width12 => WidthAt(12);
    public GridLength Width13 => WidthAt(13);
    public GridLength Width14 => WidthAt(14);
    public GridLength Width15 => WidthAt(15);
    public GridLength Width16 => WidthAt(16);
    public GridLength Width17 => WidthAt(17);

    /// <summary>视觉槽位宽度：ColumnDefinition 按槽位取值，列重排后槽位承载不同逻辑列。</summary>
    public GridLength SlotWidth0 => SlotWidthAt(0);
    public GridLength SlotWidth1 => SlotWidthAt(1);
    public GridLength SlotWidth2 => SlotWidthAt(2);
    public GridLength SlotWidth3 => SlotWidthAt(3);
    public GridLength SlotWidth4 => SlotWidthAt(4);
    public GridLength SlotWidth5 => SlotWidthAt(5);
    public GridLength SlotWidth6 => SlotWidthAt(6);
    public GridLength SlotWidth7 => SlotWidthAt(7);
    public GridLength SlotWidth8 => SlotWidthAt(8);
    public GridLength SlotWidth9 => SlotWidthAt(9);
    public GridLength SlotWidth10 => SlotWidthAt(10);
    public GridLength SlotWidth11 => SlotWidthAt(11);
    public GridLength SlotWidth12 => SlotWidthAt(12);
    public GridLength SlotWidth13 => SlotWidthAt(13);
    public GridLength SlotWidth14 => SlotWidthAt(14);
    public GridLength SlotWidth15 => SlotWidthAt(15);
    public GridLength SlotWidth16 => SlotWidthAt(16);
    public GridLength SlotWidth17 => SlotWidthAt(17);

    /// <summary>逻辑列当前所在的视觉槽位，供单元格绑定 Grid.Column。</summary>
    public int Column0 => _positionOf[0];
    public int Column1 => _positionOf[1];
    public int Column2 => _positionOf[2];
    public int Column3 => _positionOf[3];
    public int Column4 => _positionOf[4];
    public int Column5 => _positionOf[5];
    public int Column6 => _positionOf[6];
    public int Column7 => _positionOf[7];
    public int Column8 => _positionOf[8];
    public int Column9 => _positionOf[9];
    public int Column10 => _positionOf[10];
    public int Column11 => _positionOf[11];
    public int Column12 => _positionOf[12];
    public int Column13 => _positionOf[13];
    public int Column14 => _positionOf[14];
    public int Column15 => _positionOf[15];
    public int Column16 => _positionOf[16];
    public int Column17 => _positionOf[17];

    public Visibility Visible0 => VisibleAt(0);
    public Visibility Visible1 => VisibleAt(1);
    public Visibility Visible2 => VisibleAt(2);
    public Visibility Visible3 => VisibleAt(3);
    public Visibility Visible4 => VisibleAt(4);
    public Visibility Visible5 => VisibleAt(5);
    public Visibility Visible6 => VisibleAt(6);
    public Visibility Visible7 => VisibleAt(7);
    public Visibility Visible8 => VisibleAt(8);
    public Visibility Visible9 => VisibleAt(9);
    public Visibility Visible10 => VisibleAt(10);
    public Visibility Visible11 => VisibleAt(11);
    public Visibility Visible12 => VisibleAt(12);
    public Visibility Visible13 => VisibleAt(13);
    public Visibility Visible14 => VisibleAt(14);
    public Visibility Visible15 => VisibleAt(15);
    public Visibility Visible16 => VisibleAt(16);
    public Visibility Visible17 => VisibleAt(17);

    public bool IsVisible(int index) => index >= 0 && index < ColumnCount && _visible[index];

    public double GetWidth(int index) => index >= 0 && index < ColumnCount ? _widths[index] : 0;

    /// <summary>拖动表头分隔条时调用；宽度变化立即反映到所有行，落盘交给调用方的 Save。</summary>
    public void SetWidth(int index, double width)
    {
        if (index < 0 || index >= ColumnCount || !_visible[index])
        {
            return;
        }

        var clamped = Math.Max(MinWidth, Math.Round(width));
        if (Math.Abs(_widths[index] - clamped) < 0.5)
        {
            return;
        }

        _widths[index] = clamped;
        _remembered[index] = clamped;
        Raise($"Width{index}");
        Raise($"SlotWidth{_positionOf[index]}");
        Raise(nameof(TotalWidth));
    }

    /// <summary>把逻辑列拖到目标槽位（列重排）；同步所有单元格的 Grid.Column 与槽位宽度。</summary>
    public void MoveTo(int logical, int targetSlot)
    {
        if (logical < 0 || logical >= ColumnCount)
        {
            return;
        }

        targetSlot = Math.Clamp(targetSlot, 0, ColumnCount - 1);
        if (_positionOf[logical] == targetSlot)
        {
            return;
        }

        var order = _order.ToList();
        order.Remove(logical);
        order.Insert(targetSlot, logical);
        _order = order.ToArray();
        RebuildPositions();

        for (var i = 0; i < ColumnCount; i++)
        {
            Raise($"Column{i}");
            Raise($"SlotWidth{i}");
        }

        Save();
    }

    /// <summary>根据表头内的 X 坐标（DIP，相对表头）算出目标槽位。</summary>
    public int SlotAtX(double x)
    {
        var cursor = 14.0;
        for (var slot = 0; slot < ColumnCount; slot++)
        {
            var logical = _order[slot];
            var width = _visible[logical] ? Math.Max(MinWidth, _widths[logical]) : 0;
            if (x <= cursor + width + ColumnSpacing / 2)
            {
                return slot;
            }

            cursor += width + ColumnSpacing;
        }

        return ColumnCount - 1;
    }

    public void SetVisible(int index, bool visible)
    {
        if (index < 0 || index >= ColumnCount || _visible[index] == visible)
        {
            return;
        }

        if (visible)
        {
            _widths[index] = _remembered[index] >= MinWidth ? _remembered[index] : DefaultWidths[index];
        }
        else
        {
            _remembered[index] = _widths[index];
            _widths[index] = 0;
        }

        _visible[index] = visible;
        Raise($"Width{index}");
        Raise($"Visible{index}");
        Raise($"SlotWidth{_positionOf[index]}");
        Raise(nameof(TotalWidth));
        Save();
    }

    public void SetSort(int column, bool descending)
    {
        SortColumn = column;
        SortDescending = descending;
        Save();
    }

    public string GetFilter(int index) => index >= 0 && index < ColumnCount ? _filters[index] ?? "" : "";

    public bool HasAnyFilter => _filters.Any(f => !string.IsNullOrWhiteSpace(f));

    public void SetFilter(int index, string? text)
    {
        if (index < 0 || index >= ColumnCount)
        {
            return;
        }

        _filters[index] = (text ?? "").Trim();
        Save();
    }

    public void ClearFilters()
    {
        Array.Clear(_filters);
        Save();
    }

    /// <summary>恢复默认列宽、列序、显隐与排序，并立即落盘。</summary>
    public void Reset()
    {
        for (var i = 0; i < ColumnCount; i++)
        {
            _widths[i] = DefaultWidths[i];
            _remembered[i] = DefaultWidths[i];
            _visible[i] = true;
            _order[i] = i;
            _positionOf[i] = i;
        }

        SortColumn = -1;
        SortDescending = false;

        for (var i = 0; i < ColumnCount; i++)
        {
            Raise($"Width{i}");
            Raise($"Visible{i}");
            Raise($"Column{i}");
            Raise($"SlotWidth{i}");
        }

        Raise(nameof(TotalWidth));
        Save();
    }

    public void Save()
    {
        try
        {
            var state = new UiState
            {
                Widths = _remembered.ToArray(),
                Hidden = _visible.Select(visible => !visible).ToArray(),
                Order = _order.ToArray(),
                SortColumn = SortColumn,
                SortDescending = SortDescending,
                Filters = (string[])_filters.Clone()
            };
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // 界面状态写不进去不应影响下载功能。
        }
    }

    private GridLength WidthAt(int index) =>
        new(_visible[index] ? Math.Max(MinWidth, _widths[index]) : 0);

    private GridLength SlotWidthAt(int slot) =>
        new(_visible[_order[slot]] ? Math.Max(MinWidth, _widths[_order[slot]]) : 0);

    private void RebuildPositions()
    {
        for (var slot = 0; slot < ColumnCount; slot++)
        {
            _positionOf[_order[slot]] = slot;
        }
    }

    private Visibility VisibleAt(int index) =>
        _visible[index] ? Visibility.Visible : Visibility.Collapsed;

    private void Load()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return;
            }

            var state = JsonSerializer.Deserialize<UiState>(File.ReadAllText(StatePath));
            if (state is null)
            {
                return;
            }

            for (var i = 0; i < ColumnCount; i++)
            {
                if (state.Widths is { Length: ColumnCount } && state.Widths[i] >= MinWidth)
                {
                    _remembered[i] = state.Widths[i];
                    _widths[i] = state.Widths[i];
                }

                if (state.Hidden is { Length: ColumnCount } && state.Hidden[i])
                {
                    _visible[i] = false;
                    _widths[i] = 0;
                }
            }

            SortColumn = state.SortColumn is >= -1 and < ColumnCount ? state.SortColumn : -1;
            SortDescending = state.SortDescending;
            if (state.Filters is { Length: ColumnCount })
            {
                Array.Copy(state.Filters, _filters, ColumnCount);
            }

            if (state.Order is { Length: ColumnCount }
                && state.Order.Distinct().Count() == ColumnCount
                && state.Order.All(value => value is >= 0 and < ColumnCount))
            {
                _order = state.Order;
            }

            RebuildPositions();
        }
        catch
        {
            // 状态文件损坏时回退默认布局。
        }
    }

    private static string StatePath => Path.Combine(SiphonPaths.Root, "ui-state.json");

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private sealed class UiState
    {
        public double[]? Widths { get; set; }
        public bool[]? Hidden { get; set; }
        public int[]? Order { get; set; }
        public int SortColumn { get; set; } = -1;
        public bool SortDescending { get; set; }
        public string[]? Filters { get; set; }
    }
}