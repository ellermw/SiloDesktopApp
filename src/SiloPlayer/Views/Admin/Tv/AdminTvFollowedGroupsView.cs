using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>A group of a source with its checkbox: the whole line takes the press.</summary>
internal sealed partial class AdminTvFollowedGroupLine : Grid
{
    private readonly TextBlock _name = Kit.Text("", wrap: false);
    private readonly TextBlock _facts = Kit.Text("", 12, muted: true, wrap: false);
    private readonly CheckBox _box;
    private string _group = "";

    internal AdminTvFollowedGroupLine(bool first, Action<string, bool> toggle)
    {
        MinHeight = 44;
        ColumnSpacing = 12;
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        BorderBrush = AdminTvSourcesUi.Rule;
        Padding = new(12, 6, 12, 6);
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _box = new CheckBox { Content = _name, MinWidth = 0, MinHeight = 32, Padding = new(12, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _box.Click += (_, _) => toggle(_group, _box.IsChecked == true);
        Children.Add(_box);
        SetColumn(_facts, 1);
        Children.Add(_facts);
    }

    internal void Show(AdminTvFollowedGroupRow row)
    {
        _group = row.Name;
        Kit.SetText(_name, row.Label);
        Kit.SetTip(_name, row.Label);
        Kit.SetText(_facts, row.Facts);
        if (_box.IsChecked != row.IsFollowed) _box.IsChecked = row.IsFollowed;
        _box.IsEnabled = row.CanToggle;
        Kit.Named(_box, "TvSourceGroup_" + row.Name, row.Label);
        AutomationProperties.SetHelpText(_box, row.Facts);
    }
}

/// <summary>The groups of a source, each one to follow or not (WebUI <c>FollowedGroups.tsx</c>).</summary>
internal sealed class AdminTvFollowedGroupsView
{
    private readonly Func<AdminTvFollowedGroups?> _groups;
    private readonly StackPanel _views = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Button _all, _followed, _previous, _next;
    private readonly AdminTvSourcesInput _search;
    private readonly Grid _searchPart;
    private readonly LogsWrapPanel _failed, _previewFailed;
    private readonly TextBlock _none = Kit.Text("", muted: true);
    private readonly StackPanel _rows = new();
    private readonly AdminTvSourcesPlaces<AdminTvFollowedGroupRow, AdminTvFollowedGroupLine> _lines;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _pager = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _page = Kit.Polite(Kit.Text("", muted: true, wrap: false));
    private readonly TextBlock _limit = Kit.Text("", muted: true);
    private readonly TextBlock _turnsOn = Kit.Polite(Kit.Text(""));
    private readonly Grid _preview = new() { MinHeight = 20 };
    private int _shownPage = 1;

    internal StackPanel Root { get; } = new() { Spacing = 8, Visibility = Visibility.Collapsed };

    internal AdminTvFollowedGroupsView(Func<AdminTvFollowedGroups?> groups)
    {
        _groups = groups;
        Root.Children.Add(Kit.Text(Text.T("live.field.followedGroups"), medium: true));
        Root.Children.Add(AdminTvSourcesUi.Help(Text.T("live.field.followedGroupsHelp")));

        _all = View("live.channels.allGroups", "TvSourceGroupsAll", false);
        _followed = View("live.field.followedGroups", "TvSourceGroupsFollowed", true);
        _views.Children.Add(_all);
        _views.Children.Add(_followed);
        Root.Children.Add(_views);

        _search = new(Text.T("live.field.followedGroupsFind"), "TvSourceGroupsSearch", Text.T("live.field.followedGroupsFind"), 200);
        _search.Typed += text => _groups()?.SetTyped(text);
        _searchPart = AdminTvSourcesUi.UpTo(384, _search.Box);
        Root.Children.Add(_searchPart);

        _failed = AdminTvSourcesUi.Failure(Text.T("live.field.followedGroupsLoadFailed"), "TvSourceGroupsRetry", () => _groups()?.RetryAsync() ?? Task.CompletedTask);
        _failed.Margin = new(12);
        _none.Margin = new(12);
        _lines = new(_rows, at => new AdminTvFollowedGroupLine(at == 0, (name, follow) => _groups()?.Toggle(name, follow)), (line, row) => line.Show(row));
        _scroll = new ScrollViewer
        {
            Content = new StackPanel { Children = { _failed, _none, _rows } }, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        Kit.Named(_scroll, "TvSourceGroupsList", Text.T("live.field.followedGroups"));
        Root.Children.Add(AdminTvSourcesUi.UpTo(AdminTvSourcesUi.HelpWidth, new Border
        {
            Child = _scroll, MinHeight = 44, CornerRadius = new(Kit.RadiusLg), BorderThickness = new(1), BorderBrush = AdminTvSourcesUi.Rule,
        }));

        _previous = Kit.IconAction("chevron-left", Text.T("web.ui.pagination.previous"), "TvSourceGroupsPrevious", "OutlineButtonStyle");
        _next = Kit.IconAction("chevron-right", Text.T("web.ui.pagination.next"), "TvSourceGroupsNext", "OutlineButtonStyle");
        _previous.AllowFocusWhenDisabled = _next.AllowFocusWhenDisabled = true;
        _previous.Click += (_, _) => _groups()?.PreviousPage();
        _next.Click += (_, _) => _groups()?.NextPage();
        _pager.Children.Add(_page);
        _pager.Children.Add(_previous);
        _pager.Children.Add(_next);
        AutomationProperties.SetName(_pager, Text.T("live.field.followedGroups"));
        Root.Children.Add(AdminTvSourcesUi.UpTo(AdminTvSourcesUi.HelpWidth, new Border { Child = _pager }));
        Root.Children.Add(_limit);

        _previewFailed = AdminTvSourcesUi.Failure(Text.T("live.field.followedGroupsLoadFailed"), "TvSourceGroupsCountRetry", () => _groups()?.RetryPreviewAsync() ?? Task.CompletedTask);
        Kit.Named(_turnsOn, "TvSourceGroupsTurnsOn");
        _preview.Children.Add(_turnsOn);
        _preview.Children.Add(_previewFailed);
        Root.Children.Add(_preview);
    }

    private Button View(string key, string id, bool followed)
    {
        var view = Kit.Action(Text.T(key), id, style: "GhostButtonStyle");
        view.Click += (_, _) => _groups()?.ShowFollowed(followed);
        return view;
    }

    internal void Draw()
    {
        var groups = _groups();
        Kit.Show(Root, groups != null);
        if (groups == null) return;
        Kit.Show(_views, groups.OffersViews);
        Kit.SetPressed(_all, !groups.ShowsFollowed);
        Kit.SetPressed(_followed, groups.ShowsFollowed);
        Kit.Show(_searchPart, groups.OffersSearch);
        _search.Show(groups.Typed);

        var rows = groups.Rows;
        var waiting = groups.IsWaiting && rows.Count == 0;
        Kit.Show(_failed, groups.Failed);
        var none = waiting ? Text.T("common.loading") : groups.EmptyText;
        Kit.Show(_none, none != null);
        Kit.SetText(_none, none ?? "");
        _lines.Set(rows);

        Kit.Show(_pager, groups.HasPager);
        Kit.SetText(_page, groups.PageCount is { } pages
            ? Text.T("web.ui.pagination.compact", ("page", Text.Digits(groups.PageNumber)), ("pages", Text.Digits(pages)))
            : Text.T("web.ui.pagination.page", ("page", Text.Digits(groups.PageNumber))));
        _previous.IsEnabled = groups.CanGoBack;
        _next.IsEnabled = groups.CanGoNext;
        if (_shownPage != groups.PageNumber && !groups.IsWaiting)
        {
            _shownPage = groups.PageNumber;
            _scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        Kit.Show(_limit, groups.LimitText != null);
        Kit.SetText(_limit, groups.LimitText ?? "");
        // Its line stands while there may be something to say in it: the count comes and goes with every pick.
        Kit.Show(_preview, groups.HasPreview);
        Kit.Show(_previewFailed, groups.PreviewFailed);
        Kit.Show(_turnsOn, !groups.PreviewFailed);
        AdminSettingsUi.UpdateLiveText(_turnsOn, groups.TurnsOnText ?? "");
    }
}
