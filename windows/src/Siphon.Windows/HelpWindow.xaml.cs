using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Siphon.Core;

namespace Siphon.Windows;

/// <summary>
/// P1 内置帮助文档窗口：左侧文档列表，右侧 WebView2 离线渲染 docs/*.md。
/// 渲染零网络依赖（MarkdownLite），深浅色跟随系统。
/// </summary>
public sealed partial class HelpWindow : Window
{
    private readonly IReadOnlyList<HelpDocs.HelpDocument> _documents;
    private readonly bool _dark;

    public HelpWindow(Window? owner = null)
    {
        InitializeComponent();
        Title = L10n.T("Siphon 帮助文档");
        Siphon.Windows.Interop.WindowSizing.Apply(this, 980, 720, owner);

        // 渲染配色跟随主题模式：显式 dark/light，跟随系统时取应用当前 EffectiveTheme。
        var config = SiphonConfig.Load();
        _dark = config.ThemeMode switch
        {
            "dark" => true,
            "light" => false,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark
        };
        _documents = HelpDocs.List();

        if (_documents.Count == 0)
        {
            DocList.Visibility = Visibility.Collapsed;
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        foreach (var document in _documents)
        {
            DocList.Items.Add(document.Title);
        }

        DocList.SelectedIndex = 0;
    }

    private void DocList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = DocList.SelectedIndex;
        if (index < 0 || index >= _documents.Count)
        {
            return;
        }

        Browser.NavigateToString(HelpDocs.RenderHtml(_documents[index], _dark));
    }
}
