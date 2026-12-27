using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Controls.Admin.DashboardUi;

namespace SiloPlayer.Controls.Admin;

/// <summary>
/// Somebody watching a live channel, in Now Playing (WebUI <c>LiveStreamCard</c>): the channel leads, and what is on it follows. It is as high as a
/// library session's card whatever it says, so a row of either is even, and it is changed in place while the session lasts.
/// </summary>
internal sealed class DashboardLiveStreamCard
{
    /// <summary>A library card's poster, which sets that card's height.</summary>
    private const double ContentHeight = 90;

    private readonly DashboardWidgetContext _context;
    private readonly ChannelTile _tile = new(60, 20, 24) { VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _channel = Text("", 14, Bold, trim: true);
    private readonly TextBlock _program = Text("", 12, color: MutedForeground, trim: true);
    private readonly Border _tags = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly Border _avatar = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _user = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _elapsed = Text("", 10, color: MutedForeground);
    private AdminLiveEntry? _entry;
    private (string, string, string, string?) _shownTags;
    private (string, string) _shownUser;

    public Border Element { get; }

    public DashboardLiveStreamCard(DashboardWidgetContext context)
    {
        _context = context;
        _channel.TextReadingOrder = _program.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _elapsed.VerticalAlignment = VerticalAlignment.Center;
        var info = new Grid { MinHeight = ContentHeight };
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            info.RowDefinitions.Add(new RowDefinition { Height = height });
        info.Children.Add(_channel);
        Grid.SetRow(_program, 1);
        info.Children.Add(_program);
        Grid.SetRow(_tags, 2);
        info.Children.Add(_tags);
        var account = new Grid { ColumnSpacing = 6 };
        account.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        account.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        account.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        account.Children.Add(_avatar);
        Grid.SetColumn(_user, 1);
        account.Children.Add(_user);
        Grid.SetColumn(_elapsed, 2);
        account.Children.Add(_elapsed);
        Grid.SetRow(account, 4);
        info.Children.Add(account);
        var content = new Grid { ColumnSpacing = 14 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(_tile);
        Grid.SetColumn(info, 1);
        content.Children.Add(info);
        Element = new Border { Background = SurfacePanel, CornerRadius = new CornerRadius(20), Padding = new Thickness(14), Child = content };
    }

    public void Update(AdminLiveEntry entry)
    {
        if (ReferenceEquals(_entry, entry)) return;
        _entry = entry;
        var viewer = entry.Viewer;
        AutomationProperties.SetAutomationId(Element, "DashboardLiveCard:" + entry.SessionId);
        _tile.Show(new TvChannel { Name = string.IsNullOrEmpty(viewer.ChannelName) ? entry.Channel : viewer.ChannelName, Color = viewer.ChannelColor, LogoUrl = viewer.ChannelLogoUrl }, entry.LogoToken);
        if (_channel.Text != entry.Channel)
        {
            _channel.Text = entry.Channel;
            ToolTipService.SetToolTip(_channel, entry.Channel);
        }
        var program = viewer.ProgramTitle ?? "";
        if (_program.Text != program) _program.Text = program;
        _program.Visibility = program.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The lines above the tags keep the same gap to them.
        _channel.Margin = new Thickness(0, 0, 0, program.Length > 0 ? 0 : 6);
        _program.Margin = new Thickness(0, 0, 0, 6);

        var tags = (entry.Method, viewer.ClientName ?? "", viewer.ClientVersion ?? "", viewer.ProfileName);
        if (_tags.Child == null || _shownTags != tags)
        {
            _shownTags = tags;
            _tags.Child = new DashboardTagViewport(DashboardSessionBadges.For(entry));
        }
        var user = (viewer.UserId, entry.UserName);
        if (_user.Child == null || _shownUser != user)
        {
            _shownUser = user;
            (_avatar.Child, _user.Child) = NowPlayingWidget.UserViews(_context, viewer.UserId, entry.UserName);
            SetLinkFocus();
        }
    }

    public void UpdateElapsed(DateTimeOffset now)
    {
        var text = DashboardFormat.RelativeTime(_entry?.Viewer.StartedAt, now, floor: true, DashboardText.T("web.admin.dashboard.widgets.nowPlaying.justNow")) ?? "";
        if (_elapsed.Text != text) _elapsed.Text = text;
    }

    /// <summary>A card past the fit stays laid out, so a taller widget can measure it, but is hidden from sight, focus and readers.</summary>
    public void SetShown(bool shown)
    {
        Element.Opacity = shown ? 1 : 0;
        Element.IsHitTestVisible = shown;
        AutomationProperties.SetAccessibilityView(Element, shown ? AccessibilityView.Content : AccessibilityView.Raw);
        SetLinkFocus();
    }

    private void SetLinkFocus()
    {
        foreach (var link in new[] { _avatar.Child, _user.Child }.OfType<Button>()) link.IsTabStop = link.IsEnabled = Element.IsHitTestVisible;
    }
}
