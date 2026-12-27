using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Models.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Shared = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What a row does when something in it is pressed.</summary>
internal interface IAdminTvSourceChannelRowHost
{
    AdminTvLogos? Logos { get; }
    void Choose(AdminTvSourceChannel channel, bool on, bool extend);
    void Turn(AdminTvSourceChannel channel, bool on);
    void Edit(AdminTvSourceChannel channel);
    void PickGuide(AdminTvSourceChannel channel, FrameworkElement at);
}

/// <summary>Everything a row shows.</summary>
/// <param name="IsOn">Where its switch stands, which can be ahead of the channel while a write runs.</param>
/// <param name="CanMatch">A guide can be picked for it.</param>
/// <param name="SourceEnabled">Its source is on: only then is the time counted until an unlisted channel is removed.</param>
internal sealed record AdminTvSourceChannelRowState(AdminTvSourceChannel Channel, bool Selected, bool IsOn, bool CanMatch, bool SourceEnabled);

/// <summary>
/// One channel of a source (WebUI <c>SourceChannelRow</c>): chosen, matched to a guide, turned on or off, or edited. The row is reused for the
/// channel at its place of the next page.
/// </summary>
internal sealed class AdminTvSourceChannelRow : AdminTvSourceChannelLine
{
    internal const double WideTile = 56, NarrowTile = 48;

    private readonly CheckBox _check = new() { MinWidth = 0, Padding = new(0), IsThreeState = false, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _number = AdminTvChannelTable.NumberText();
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _name = AdminTvSourceChannelsUi.Name(medium: true);
    private readonly TextBlock _goneText = new();
    private readonly Border _gone, _unplayable;
    private readonly StackPanel _names = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _group = AdminTvSourceChannelsUi.Name(12, muted: true);
    private TextBlock? _codecs, _since;
    private readonly StackPanel _guide = new();
    private readonly TextBlock _match = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _key = AdminTvSourceChannelsUi.Key();
    private readonly TextBlock _choose = Kit.Decorative(Kit.Text(Text.T("live.suggest.choose"), 12, wrap: false));
    private readonly Grid _guideCell = new();
    private readonly Button _pick = new() { Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
    private readonly ToggleSwitch _switch = AdminTvSourceChannelsUi.Switch();
    private readonly Button _edit;
    private bool? _canMatch;
    private bool _syncing;

    internal AdminTvSourceChannelRowState? State { get; private set; }

    internal AdminTvSourceChannelRow(IAdminTvSourceChannelRowHost host)
    {
        _tile = new(WideTile, 36, Kit.RadiusLg, 12, () => host.Logos);
        _check.Click += (_, _) => host.Choose(State!.Channel, _check.IsChecked == true, AdminTvChannelRow.IsShiftDown());
        Cells[SelectCell] = _check;
        Cells[NumberCell] = _number;

        var channel = new Grid { ColumnSpacing = 8 };
        channel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        channel.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        channel.Children.Add(_tile);
        _gone = Kit.Badge(_goneText);
        _unplayable = Kit.Badge(new TextBlock { Text = Text.T("live.channels.unplayable") });
        var first = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true };
        foreach (var part in new FrameworkElement[] { _name, _gone, _unplayable }) first.Children.Add(part);
        _names.Children.Add(first);
        _names.Children.Add(_group);
        Grid.SetColumn(_names, 1);
        channel.Children.Add(_names);
        Cells[ChannelCell] = channel;

        _choose.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        foreach (var line in new[] { _match, _key, _choose })
        {
            line.HorizontalAlignment = HorizontalAlignment.Left;
            _guide.Children.Add(line);
        }
        _pick.MinHeight = _pick.MinWidth = 0;
        _pick.Padding = new(6, 2, 6, 2);
        _pick.Margin = new(-6, 0, -6, 0);
        _pick.CornerRadius = new(Kit.RadiusMd);
        _pick.HorizontalAlignment = HorizontalAlignment.Left;
        _pick.HorizontalContentAlignment = HorizontalAlignment.Left;
        _pick.Click += (_, _) => host.PickGuide(State!.Channel, _pick);
        _guideCell.Children.Add(_pick);
        Cells[GuideCell] = _guideCell;

        _switch.Toggled += (_, _) => { if (!_syncing) host.Turn(State!.Channel, _switch.IsOn); };
        Cells[SwitchCell] = _switch;
        _edit = Kit.IconAction("pencil", "", "");
        _edit.Content = Kit.Icon("pencil", 14);
        Kit.SetTip(_edit, Text.T("live.channels.editShort"));
        _edit.Click += (_, _) => host.Edit(State!.Channel);
        Cells[EditCell] = _edit;
        AddCells();

        Background = Kit.Clear;
        PointerEntered += (_, _) => Background = Ui.Brush("SurfaceHoverBrush");
        PointerExited += (_, _) => Background = Kit.Clear;
    }

    protected override void Follow(bool wide) => _tile.Resize(wide ? WideTile : NarrowTile, 36);

    internal void Update(AdminTvSourceChannelRowState state)
    {
        // What was pressed and refused stands otherwise than the row says, also when nothing else changed.
        if (_check.IsChecked != state.Selected) _check.IsChecked = state.Selected;
        _syncing = true;
        try { AdminTvSourceChannelsUi.SetOn(_switch, state.IsOn); }
        finally { _syncing = false; }
        if (State == state) return;
        var before = State;
        State = state;
        var channel = state.Channel;

        if (before?.Channel.ChannelId != channel.ChannelId || before.Channel.Name != channel.Name)
        {
            Kit.Named(_check, "TvSourceChannelSelect_" + channel.ChannelId, Text.T("live.channels.chooseOne", ("name", channel.Name)));
            Kit.Named(_switch, "TvSourceChannelSwitch_" + channel.ChannelId, Text.T("live.channels.enable", ("name", channel.Name)));
            Kit.Named(_edit, "TvSourceChannelEdit_" + channel.ChannelId, Text.T("live.channels.edit", ("name", channel.Name)));
            Kit.Named(_name, "TvSourceChannelName_" + channel.ChannelId);
            AutomationProperties.SetAutomationId(_pick, "TvSourceChannelGuide_" + channel.ChannelId);
        }
        if (!ReferenceEquals(before?.Channel, channel))
        {
            var number = string.IsNullOrEmpty(channel.Number) ? null : channel.Number;
            Kit.SetText(_number, number ?? Shared.None);
            Kit.SetTip(_number, number);
            _tile.Show(new AdminTvListChannel { Id = channel.ChannelId, Name = channel.Name, LogoUrl = channel.LogoUrl });
            Kit.SetText(_name, channel.Name);
            Kit.SetTip(_name, channel.Name);
            Kit.SetText(_group, channel.SourceGroup ?? "");
            Kit.SetTip(_group, string.IsNullOrEmpty(channel.SourceGroup) ? null : channel.SourceGroup);
            Parts.Show(_group, !string.IsNullOrEmpty(channel.SourceGroup));
            ShowUnplayable(Presentation.UnplayableText(channel));
        }
        var gone = Presentation.GoneText(channel, state.SourceEnabled);
        Kit.SetText(_goneText, gone ?? "");
        Parts.Show(_gone, gone != null);
        ShowGuide(state);
    }

    private void ShowUnplayable((string Codecs, string When)? why)
    {
        Parts.Show(_unplayable, why != null);
        if (why is { } said && _codecs == null)
        {
            _names.Children.Insert(1, _codecs = Kit.Text("", 12, muted: true));
            _names.Children.Insert(2, _since = Kit.Text("", 12, muted: true));
        }
        if (_codecs == null || _since == null) return;
        Parts.Show(_codecs, why != null);
        Parts.Show(_since, why != null);
        Kit.SetText(_codecs, why?.Codecs ?? "");
        Kit.SetText(_since, why?.When ?? "");
    }

    /// <summary>What the channel's guide is, as a button that opens the guide channels for it; only that where none can be picked.</summary>
    private void ShowGuide(AdminTvSourceChannelRowState state)
    {
        var channel = state.Channel;
        var match = Presentation.MatchText(channel.Guide.Match);
        Kit.SetText(_match, match);
        _match.Foreground = channel.HasGuide ? Kit.Ink : Kit.Muted;
        Kit.SetText(_key, channel.Guide.ChannelKey ?? "");
        Parts.Show(_key, !string.IsNullOrEmpty(channel.Guide.ChannelKey));
        Parts.Show(_choose, state.CanMatch && !channel.HasGuide && !channel.Guide.IsOff);
        Kit.SetTip(_guideCell, Presentation.MatchReason(channel.Guide.Match));
        if (_canMatch != state.CanMatch)
        {
            _canMatch = state.CanMatch;
            _pick.Content = null;
            _guideCell.Children.Remove(_guide);
            if (state.CanMatch) _pick.Content = _guide;
            else _guideCell.Children.Add(_guide);
            Parts.Show(_pick, state.CanMatch);
        }
        // Named by what it shows, then by what it does.
        AutomationProperties.SetName(_pick, string.Join(", ", new[] { match, channel.Guide.ChannelKey, Text.T("live.suggest.open", ("name", channel.Name)) }.Where(part => !string.IsNullOrEmpty(part))));
    }
}
