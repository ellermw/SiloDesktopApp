using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The Sources page itself (WebUI <c>AdminTvSources.tsx</c>): four tabs over the channel sources, the guides, what is being watched and how channels
/// have played, with the notices about all of them above.
/// </summary>
internal sealed partial class AdminTvSourcesListView : AdminTvSourcesView
{
    private static readonly (AdminTvSourcesTab Tab, string Icon, string Id)[] Tabs =
    [
        (AdminTvSourcesTab.Channels, "antenna", "Channels"), (AdminTvSourcesTab.Guides, "calendar-clock", "Guides"),
        (AdminTvSourcesTab.Watching, "radio", "Watching"), (AdminTvSourcesTab.Playback, "gauge", "Playback"),
    ];

    private readonly AdminTvSourcesController _controller;
    private readonly Button _addSource, _addGuide;
    private readonly Border _notInBuild;
    private readonly StackPanel _whole = new() { Spacing = 20 };
    private readonly ScrollViewer _strip;
    private readonly Dictionary<AdminTvSourcesTab, AdminTvSourcesTabButton> _tabs = [];
    private readonly StackPanel _notices = new() { Spacing = 20 };
    private readonly TextBlock _offText = Kit.Polite(Kit.Named(Kit.Text(""), "TvSourcesOffNotice"));
    private readonly Border _off, _held;
    private readonly TextBlock _heldTitle = Kit.Text("");
    private readonly StackPanel _heldSources = new() { Spacing = 8 };
    private readonly StackPanel _channels = new() { Spacing = 20 }, _guides = new();
    private readonly AdminTvSourcesStreamsView _streams;
    private readonly AdminTvSourcesPlaybackView _playback;
    private string? _heldKey;
    private bool _drawn;

    internal override AdminTvSourcesModel Model => _controller;
    internal override bool IsDrawn => _drawn;

    internal AdminTvSourcesListView(AdminTvSourcesHost host, AdminTvSourcesController controller) : base(host)
    {
        _controller = controller;
        controller.Added += (kind, id) => host.Go((kind == AdminTvNewSourceKind.Guide ? AdminTvSourcesLinks.Guide(id) : AdminTvSourcesLinks.Source(id)) + "?added=1");

        _addSource = Add("live.sources.add", "TvSourcesAdd", AdminTvNewSourceKind.Tuner, "AccentButtonStyle", 36);
        _addGuide = Add("live.sources.addGuide", "TvSourcesAddGuide", AdminTvNewSourceKind.Guide, "AccentButtonStyle", 36);
        Root.Children.Add(new LogsPageHeader(Text.T("setup.sources"), Text.T("live.sources.subtitle"), new Grid { Children = { _addSource, _addGuide } }).LimitSubtitleToMeasure());

        _notInBuild = Kit.Subtle(Kit.Polite(Kit.Named(Kit.Text(Text.T("live.off.unavailable")), "TvSourcesNotInBuild")));
        _notInBuild.Padding = new(24);
        _notInBuild.CornerRadius = new(Kit.Radius2Xl);
        Root.Children.Add(_notInBuild);

        _strip = BuildTabs();
        _whole.Children.Add(new Border { Child = _strip, BorderThickness = new(0, 0, 0, 1), BorderBrush = Kit.Line });

        _off = Kit.Subtle(_offText);
        _held = Kit.Warning("circle-pause", new StackPanel { Spacing = 8, Children = { Kit.Named(_heldTitle, "TvSourcesHeldNotice"), _heldSources } });
        _notices.Children.Add(_off);
        _notices.Children.Add(_held);
        _whole.Children.Add(_notices);

        BuildSetup();
        _channels.Children.Add(_setup);
        BuildLists();
        _channels.Children.Add(_sources.Card.Root);
        _guides.Children.Add(_guideSources.Card.Root);
        _streams = new(host, () => _controller.Streams);
        _playback = new(host, () => _controller.Playback);
        foreach (var panel in new FrameworkElement[] { _channels, _guides, _streams.Card.Root, _playback.Card.Root }) _whole.Children.Add(panel);
        Root.Children.Add(_whole);
        Cover();
    }

    private Button Add(string key, string id, AdminTvNewSourceKind kind, string style, double height)
    {
        var add = Kit.Action(Text.T(key), id, "plus", style, height);
        add.HorizontalAlignment = HorizontalAlignment.Right;
        add.Click += (_, _) => _controller.StartAdding(kind);
        return add;
    }

    // --- Coming and going ---------------------------------------------------------------

    internal override void Open()
    {
        var adding = Host.Request.Get("add");
        _controller.Open(AdminTvSourcesController.TabOf(Host.Request.Get("tab")), AdminTvSourcesController.AddingOf(adding));
        // The address that opens the dialog opens it once.
        if (adding != null) Host.Replace(Host.Request.WithQuery("add", null));
    }

    internal override void Cover()
    {
        _drawn = false;
        var tab = AdminTvSourcesController.TabOf(Host.Request.Get("tab"));
        Kit.Show(_notInBuild, false);
        Kit.Show(_whole, true);
        Kit.Show(_notices, false);
        Kit.Show(_setup, false);
        ShowTab(tab);
        foreach (var each in _tabs.Values) each.Count(null);
        _sources.Cover();
        _guideSources.Cover();
        _streams.Cover();
        _playback.Cover();
    }

    private void ShowTab(AdminTvSourcesTab tab)
    {
        foreach (var (each, button) in _tabs) button.Mark(each == tab);
        Kit.Show(_channels, tab == AdminTvSourcesTab.Channels);
        Kit.Show(_guides, tab == AdminTvSourcesTab.Guides);
        Kit.Show(_streams.Card.Root, tab == AdminTvSourcesTab.Watching);
        Kit.Show(_playback.Card.Root, tab == AdminTvSourcesTab.Playback);
        Offer(_addSource, tab == AdminTvSourcesTab.Channels);
        Offer(_addGuide, tab == AdminTvSourcesTab.Guides);
    }

    /// <summary>A button that this tab does not have keeps its room: on a narrow window the tabs would go up and down under the pointer without it.</summary>
    private static void Offer(Button button, bool offered)
    {
        Kit.Show(button, true);
        button.Opacity = offered ? 1 : 0;
        button.IsHitTestVisible = button.IsTabStop = offered;
        AutomationProperties.SetAccessibilityView(button, offered ? AccessibilityView.Content : AccessibilityView.Raw);
    }

    // --- The tabs --------------------------------------------------------------------------

    private ScrollViewer BuildTabs()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        for (var at = 0; at < Tabs.Length; at++)
        {
            var (tab, icon, id) = Tabs[at];
            var place = at;
            var button = new AdminTvSourcesTabButton(AdminTvSourcesController.TitleOf(tab), icon, "TvSourcesTab" + id, counts: tab != AdminTvSourcesTab.Playback);
            button.Click += (_, _) => Turn(tab);
            button.KeyDown += (_, args) =>
            {
                var next = args.Key switch
                {
                    VirtualKey.Left => (place + Tabs.Length - 1) % Tabs.Length, VirtualKey.Right => (place + 1) % Tabs.Length,
                    VirtualKey.Home => 0, VirtualKey.End => Tabs.Length - 1, _ => -1,
                };
                if (next < 0) return;
                args.Handled = true;
                Turn(Tabs[next].Tab);
                _tabs[Tabs[next].Tab].Focus(FocusState.Keyboard);
            };
            _tabs.Add(tab, button);
            row.Children.Add(button);
        }
        AutomationProperties.SetName(row, Text.T("setup.sources"));
        return new ScrollViewer
        {
            Content = row, IsTabStop = false, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private void Turn(AdminTvSourcesTab tab)
    {
        if (tab == _controller.Tab || _controller.Owner == null) return;
        _controller.SetTab(tab);
        Host.Replace(Host.Request.WithQuery("tab", AdminTvSourcesController.ValueOf(tab)).WithQuery("add", null));
        _tabs[tab].StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = double.NaN });
    }

    // --- Drawing ----------------------------------------------------------------------------

    internal override void Draw()
    {
        if (_controller.Owner == null) return;
        if (_controller.IsNotInBuild)
        {
            _drawn = true;
            Kit.Show(_whole, false);
            Kit.Show(_addSource, false);
            Kit.Show(_addGuide, false);
            Kit.Show(_notInBuild, true);
            return;
        }
        Kit.Show(_notInBuild, false);
        Kit.Show(_whole, true);
        ShowTab(_controller.Tab);
        if (_controller.IsOpening) return;
        foreach (var (tab, button) in _tabs) button.Count(_controller.CountOf(tab));
        DrawNotices();
        switch (_controller.Tab)
        {
            case AdminTvSourcesTab.Channels:
                DrawSetup();
                _sources.Draw(_controller.Sources, _controller.SourcesFailed, _controller.IsSwitching);
                _drawn = true;
                break;
            case AdminTvSourcesTab.Guides:
                _guideSources.Draw(_controller.Guides, _controller.GuidesFailed, _controller.IsSwitching);
                _drawn = true;
                break;
            case AdminTvSourcesTab.Watching: _drawn = _streams.Draw(); break;
            default: _drawn = _playback.Draw(); break;
        }
    }

    private void DrawNotices()
    {
        var off = _controller.ListOffNotice;
        Kit.Show(_off, off != null);
        if (off != null) AdminTvSourcesUi.SetRich(_offText, off, Host.Opener(AdminTvSourcesLinks.Settings));

        var held = _controller.HeldSources;
        Kit.Show(_held, held.Count > 0);
        var key = string.Join('\n', held);
        if (key != _heldKey)
        {
            _heldKey = key;
            AdminSettingsUi.UpdateLiveText(_heldTitle, held.Count > 0 ? Text.Counted("live.held.noticeTitle", held.Count) : "");
            _heldSources.Children.Clear();
            foreach (var source in held)
            {
                var name = Kit.Text(source.Name, medium: true);
                name.TextReadingOrder = TextReadingOrder.DetectFromContent;
                _heldSources.Children.Add(new StackPanel { Spacing = 2, Children = { Kit.Link(name, "TvSourcesHeld_" + source.Href, Host.Opener(source.Href)), Kit.Text(source.Text, 12, muted: true) } });
            }
        }
        Kit.Show(_notices, off != null || held.Count > 0);
    }

    internal override void Fit(double window)
    {
        _sources.Fit(window);
        _guideSources.Fit(window);
        _streams.Fit(window);
        _playback.Fit(window);
        FitSetup(window);
    }

    // --- Questions ---------------------------------------------------------------------------

    internal override string? Asked => _controller.Adding != null ? "add" : _controller.Asking != null ? "switch" : _controller.Streams?.Asking != null ? "stop" : null;

    internal override AdminTvSourcesDialog Ask(string question) => question switch
    {
        "add" => AdminTvNewSourceDialog.Create(Host, _controller, _controller.Adding!),
        "switch" => AdminTvSourcesDialog.Switch(Host, () => _controller.Asking, _controller.ConfirmSwitchAsync, _controller.CloseSwitch),
        _ => AdminTvSourcesDialog.Confirm(Host, "TvSourcesStopDialog", () => _controller.Streams?.Asking?.Question, () => _controller.Streams?.ConfirmStopAsync() ?? Task.CompletedTask,
            () => _controller.Streams?.CloseStop(), () => _controller.Streams?.Asking?.Working == true),
    };
}

/// <summary>A tab with its icon and its count. The count has its room before it is known.</summary>
internal sealed partial class AdminTvSourcesTabButton : Button
{
    private readonly TextBlock _label;
    private readonly Viewbox _on, _off;
    private readonly Border _line = new() { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, Background = Kit.Ink };
    private readonly TextBlock _count = new() { FontSize = 10, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _chip;
    private readonly string _name;
    private bool _marked;

    internal AdminTvSourcesTabButton(string name, string icon, string id, bool counts)
    {
        _name = name;
        Style = (Style)Application.Current.Resources["GhostButtonStyle"];
        Height = 38;
        MinHeight = MinWidth = 0;
        Padding = new(0);
        CornerRadius = new(Kit.RadiusMd, Kit.RadiusMd, 0, 0);
        _label = Kit.Text(name, medium: true, wrap: false);
        _on = AdminTvSourcesUi.Icon(icon, 16, Kit.Ink);
        _off = AdminTvSourcesUi.Icon(icon, 16, Kit.Muted);
        _chip = new Border
        {
            Child = _count, CornerRadius = new(6), Padding = new(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center, Visibility = counts ? Visibility.Visible : Visibility.Collapsed,
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_count, FontNumeralAlignment.Tabular);
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new Grid { Children = { _on, _off } });
        words.Children.Add(_label);
        words.Children.Add(_chip);
        Content = new Grid { Height = 38, Children = { words, _line } };
        Kit.Named(this, id, name);
        Mark(false, always: true);
        Count(null);
    }

    internal void Mark(bool on) => Mark(on, always: false);

    private void Mark(bool on, bool always)
    {
        if (on == _marked && !always) return;
        _marked = on;
        _label.Foreground = on ? Kit.Ink : Kit.Muted;
        Kit.Show(_on, on);
        Kit.Show(_off, !on);
        _line.Opacity = on ? 1 : 0;
        AutomationProperties.SetItemStatus(this, on ? "selected" : "");
    }

    internal void Count(int? count)
    {
        _chip.Opacity = count == null ? 0 : 1;
        var text = count > 99 ? "99+" : Text.Digits(count ?? 0);
        if (_count.Text == text && _chip.Tag as int? == count) return;
        _chip.Tag = count;
        _count.Text = text;
        _count.Foreground = count > 0 ? Ui.Brush("AccentBrush") : Kit.Muted;
        _chip.Background = count > 0 ? Ui.Tint("AccentBrush", .1, Ui.Primary) : Ui.Brush("SurfaceBrush");
        AutomationProperties.SetName(this, count == null || _chip.Visibility == Visibility.Collapsed ? _name : _name + " " + text);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ButtonAutomationPeer(this);
}
