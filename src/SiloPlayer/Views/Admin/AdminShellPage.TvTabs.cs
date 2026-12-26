using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Admin;
using A = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The pages of the Live topic in a strip over each of them, on a window too narrow for the sidebar (WebUI <c>AdminLayout.tsx</c>, <c>isTv</c>). It
/// shows the pages there are, and stands still while the page under it scrolls.
/// </summary>
public sealed partial class AdminShellPage
{
    private readonly Border _tvTabs = new() { Visibility = Visibility.Collapsed, BorderThickness = new(0, 0, 0, 1) };
    private string? _tvTabsKey;

    /// <summary>Shows the strip where it belongs, on the column of the page under it, and marks the page shown.</summary>
    private void RefreshTvTabs()
    {
        var pages = _narrow && AdminTvNavigation.Owns(_request.Route)
            ? AdminTvNavigation.Topic.Leaves.Where(leaf => _registry.IsVisible(leaf.Route)).ToArray() : [];
        _tvTabs.Visibility = pages.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (pages.Length == 0) return;
        if (_tvTabs.Parent == null)
        {
            _tvTabs.BorderBrush = A.Brush("BorderBrush");
            AutomationProperties.SetAutomationId(_tvTabs, "AdminTvTabs");
            _contentColumn.Children.Add(_tvTabs);
        }
        // A page that scrolls under the gutters has them inside it: the strip then keeps its own.
        var gutter = _frame.Content is IAdminGutterScrollPage ? _gutter : 0;
        _tvTabs.Margin = new Thickness(gutter, 0, gutter, 16);
        _tvTabs.MaxWidth = ContentMaxWidth;

        var beside = ActualWidth >= 640;
        var current = AdminTvNavigation.SidebarRoute(_request.Route);
        var key = beside + "\n" + current + "\n" + string.Join(' ', pages.Select(page => page.Route));
        if (_tvTabsKey == key) return;
        _tvTabsKey = key;
        var row = new AdminLibrariesUi.FlexWrapStretchPanel { ColumnSpacing = 0, RowSpacing = 0 };
        AutomationProperties.SetName(row, AdminText.T(AdminTvNavigation.Topic.LabelKey));
        foreach (var page in pages) row.Children.Add(TvTab(page, page.Route == current, beside));
        _tvTabs.Child = row;
    }

    private Button TvTab(AdminNavLeaf page, bool active, bool beside)
    {
        var color = active ? A.Foreground : A.Muted;
        var label = new TextBlock
        {
            Text = AdminText.T(page.SidebarLabelKey), FontSize = beside ? 14 : 11, FontWeight = FontWeights.Medium, Foreground = A.Solid(color),
            TextWrapping = TextWrapping.NoWrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var icon = A.Icon(page.Icon, 16, color);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var content = new StackPanel
        {
            Orientation = beside ? Orientation.Horizontal : Orientation.Vertical, Spacing = beside ? 8 : 4,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { icon, label },
        };
        // The line under the current page is part of the button, so that the strip keeps its height.
        var tab = A.Plain(new Border { Child = content, MinHeight = 48, Padding = new(4, 8, 4, 6), BorderThickness = new(0, 0, 0, 2), BorderBrush = active ? A.Solid(color) : new SolidColorBrush(Colors.Transparent) },
            label.Text);
        tab.HorizontalAlignment = HorizontalAlignment.Stretch;
        tab.CornerRadius = new(0);
        AutomationProperties.SetAutomationId(tab, "AdminTvTab_" + page.Route);
        AutomationProperties.SetItemStatus(tab, active ? "current page" : "");
        tab.Click += (_, _) => { if (!active) Navigate(new AdminRouteRequest(page.Route)); };
        return tab;
    }
}
