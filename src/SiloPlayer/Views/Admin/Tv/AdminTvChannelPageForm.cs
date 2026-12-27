using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using PageUi = SiloPlayer.Views.Admin.Tv.AdminTvChannelPageUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// What is known of a channel before its page has read it, from its row in the list or from an earlier visit: the texts stand unseen behind the
/// placeholders, so that these take as many lines as what comes. What is not known is null, and has the room of a usual channel's.
/// </summary>
internal sealed record AdminTvChannelPageExpected(bool IsLive = false, bool IsEnabled = true)
{
    public string? Title { get; init; }
    public string? Number { get; init; }
    /// <summary>What is said of the schedule.</summary>
    public string? Facts { get; init; }
    /// <summary>What the closed sections say.</summary>
    public string? Collections { get; init; }
    public string? Appearance { get; init; }
    public AdminTvSourceNote? NameNote { get; init; }
    public AdminTvSourceNote? NumberNote { get; init; }
    public (string Id, string Name, IReadOnlyList<string> States)? Source { get; init; }

    /// <summary>As a visit leaves it.</summary>
    internal static AdminTvChannelPageExpected Of(AdminTvChannelPageController controller, AdminTvChannelRecord channel) => new(controller.IsLive, channel.Enabled)
    {
        Title = channel.Name, Number = channel.Number, Facts = controller.Subtitle, Collections = controller.MembershipsSummary, Appearance = controller.AppearanceSummary,
        NameNote = controller.NameNote, NumberNote = controller.NumberNote, Source = controller.SourceId is { } source ? (source, controller.SourceName, controller.LiveStates) : null,
    };

    /// <summary>As a row of the list says it. What a row does not say is taken from an earlier visit.</summary>
    internal static AdminTvChannelPageExpected Of(AdminTvListChannel row, IReadOnlyList<AdminTvListCollection>? offered, AdminTvChannelPageExpected? before)
    {
        var names = row.Collections.Select(id => offered?.FirstOrDefault(collection => collection.Id == id)?.Name).OfType<string>().ToArray();
        var expected = new AdminTvChannelPageExpected(row.Live != null, row.Enabled)
        {
            Title = row.Name, Number = row.Number, Appearance = before?.Appearance,
            Facts = string.Join(Text.Separator, AdminTvChannelPageController.ScheduleFacts(row.HasRule, row.Schedule?.BuiltAt, row.Schedule?.CandidateCount, row.Schedule?.HorizonAt)),
            Collections = row.Collections.Count == 0 ? Text.T("builder.memberships.inNone") : names.Length == row.Collections.Count ? AppStrings.JoinList(names) : before?.Collections,
        };
        if (row.Live is not { } live) return expected;
        // The source's own values are not in the row: only that they are not the channel's. How its numbers are used is known only from a visit.
        return expected with
        {
            NameNote = live.NameOverridden ? before?.NameNote ?? new(Text.T("channels.live.sourceName", ("name", "Channel")), Text.T("channels.live.useSourceName")) : null,
            NumberNote = live.NumberOverridden ? before?.NumberNote ?? new(Text.T("channels.live.sourceNumber", ("number", "10")), Text.T("channels.live.useSourceNumber"))
                : before?.NumberNote is { Action: null } always ? always : null,
            Source = (live.Source.Id, live.Source.Name, AdminTvChannelPageController.StatesOf(live.Present, live.Source.Enabled)),
        };
    }
}

/// <summary>What the page does for the form in it.</summary>
internal interface IAdminTvChannelPageHost
{
    AdminTvLogos? Logos { get; }
    bool CanOpen(string href);
    void Open(string href);
    /// <summary>Asks for an image from the computer and stages it.</summary>
    void Choose(AdminTvChannelImage which);
    /// <summary>Draws the page once more, on the next turn.</summary>
    void Redraw();
}

/// <summary>
/// The form of a channel, a virtual or a live one. Its views are made once, with placeholders over what is not known yet, and only ever changed in place.
/// </summary>
internal abstract class AdminTvChannelPageForm
{
    protected const string ListHref = "/admin/tv/channels";

    protected readonly IAdminTvChannelPageHost Host;
    protected readonly AdminTvChannelPageController Controller;
    protected readonly AdminTvChannelPageCover Cover = new();
    protected readonly AdminTvChannelPageTouch Touch = new();
    protected readonly AdminTvChannelPagePanels Panels = new();
    protected readonly AdminTvChannelPageNotices Notices;

    /// <summary>What takes the keyboard after a save: the title is no control, so it takes it for the moment only.</summary>
    private readonly ContentControl _title = new() { IsTabStop = false, UseSystemFocusVisuals = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    internal StackPanel Root { get; } = new();
    internal abstract bool IsLive { get; }
    /// <summary>The placeholders are gone.</summary>
    internal bool IsDrawn => !Cover.Covers;

    protected AdminTvChannelPageForm(IAdminTvChannelPageHost host, AdminTvChannelPageController controller)
    {
        (Host, Controller) = (host, controller);
        Notices = new(controller, Touch);
        _title.LostFocus += (_, _) => _title.IsTabStop = false;
    }

    /// <summary>"All channels", a little before the column's start as in the WebUI.</summary>
    protected Button BackLink()
    {
        var back = Touch.Add(PageUi.Action(Text.T("channels.all"), "TvChannelPageBack", "arrow-left", "GhostButtonStyle"));
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Margin = new(-8, 0, 0, 0);
        back.Click += (_, _) => Host.Open(ListHref);
        return back;
    }

    /// <summary>The menu of program types.</summary>
    protected IReadOnlyList<AdminTvChannelPageOption> Kinds { get; } =
        [.. AdminTvChannelDraft.Kinds.Prepend("").Append(AdminTvChannelDraft.NoKind).Select(kind => new AdminTvChannelPageOption(kind, AdminTvChannelDraft.KindText(kind)))];

    protected static AdminTvChannelPageField KindField(FrameworkElement view, AdminTvChannelPageSelect kind) =>
        new(Text.T("channels.field.programKind"), view, kind.Box, Text.T("channels.field.programKindHelp"));

    protected ContentControl TitleOf(FrameworkElement title)
    {
        _title.Content = title;
        AutomationProperties.SetAutomationId(_title, "TvChannelPageHeading");
        return _title;
    }

    internal void Reveal()
    {
        Cover.Lift();
        Draw();
    }

    internal abstract void Draw();

    internal virtual void Fit(double window)
    {
        Touch.Fit(window);
        Panels.Fit(window);
    }

    /// <summary>Opens the section a field is in, and answers the control that takes the keyboard.</summary>
    protected abstract Control? Target(AdminTvChannelFocus where);

    internal Control? Find(AdminTvChannelFocus where)
    {
        if (where != AdminTvChannelFocus.Title) return Target(where);
        _title.IsTabStop = true;
        AutomationProperties.SetName(_title, Controller.Title);
        return _title;
    }
}

/// <summary>What is said of the channel as a whole, over its panels: a conflict, what a reload did, a write that failed, and what one found.</summary>
internal sealed class AdminTvChannelPageNotices
{
    private readonly AdminTvChannelPageController _controller;
    private readonly StackPanel _conflict = new() { Spacing = 8 }, _error = new() { Spacing = 4 }, _warningLines = new() { Spacing = 4 };
    private readonly TextBlock _conflictText = Assertive(Kit.Named(Kit.Text(""), "TvChannelPageConflict"));
    private readonly TextBlock _updated = Kit.Polite(Kit.Named(Kit.Text(""), "TvChannelPageReloaded")), _kept = Kit.Polite(Kit.Text("")), _overwrites = Kit.Polite(Kit.Text(""));
    private readonly TextBlock _errorText = Assertive(Kit.Named(Kit.Text(""), "TvChannelPageError"));
    private readonly StackPanel _others = new() { Spacing = 4 };
    private readonly Border _reloaded, _warnings;
    private readonly Button _reload;
    private readonly StackPanel _uncertain = new() { Spacing = 8 };
    private readonly TextBlock _matches = Kit.Polite(Kit.Text(""));
    private readonly Button _checkList, _checkedList;
    private string _othersKey = "", _warningsKey = "";

    internal IReadOnlyList<FrameworkElement> Views => [_conflict, _reloaded, _error, _uncertain, _warnings];

    internal AdminTvChannelPageNotices(AdminTvChannelPageController controller, AdminTvChannelPageTouch touch)
    {
        _controller = controller;
        _reload = touch.Add(Kit.Action(Text.T("web.admin.common.editorConflict.reload"), "TvChannelPageReload"));
        _reload.HorizontalAlignment = HorizontalAlignment.Left;
        _reload.Click += (_, _) => _ = controller.ReloadAsync();
        _conflict.Children.Add(_conflictText);
        _conflict.Children.Add(_reload);
        _overwrites.Foreground = Ui.Brush("WarningLabelBrush");
        _reloaded = Kit.Subtle(new StackPanel { Spacing = 4, Children = { _updated, _kept, _overwrites } });
        _errorText.Foreground = Ui.Solid(Ui.Destructive);
        _error.Children.Add(_errorText);
        _error.Children.Add(_others);
        _checkList = touch.Add(Kit.Action(Text.T("builder.save.check"), "TvChannelPageCheckList"));
        _checkList.Click += (_, _) => _ = controller.CheckCreationAsync();
        _checkedList = touch.Add(Kit.Action(Text.T("builder.save.checked"), "TvChannelPageCheckedList"));
        _checkList.HorizontalAlignment = _checkedList.HorizontalAlignment = HorizontalAlignment.Left;
        _checkedList.Click += (_, _) => controller.ConfirmChannelNotCreated();
        _uncertain.Children.Add(Assertive(Kit.Text(Text.T("builder.save.uncertain"))));
        _uncertain.Children.Add(_checkList);
        _uncertain.Children.Add(_matches);
        _uncertain.Children.Add(_checkedList);
        _warnings = Kit.Named(Kit.Warning("triangle-alert", _warningLines), "TvChannelPageWarnings");
        foreach (var view in Views) view.Visibility = Visibility.Collapsed;
    }

    private static TextBlock Assertive(TextBlock text)
    {
        AutomationProperties.SetLiveSetting(text, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        return text;
    }

    internal void Draw()
    {
        var conflict = _controller.HasConflict;
        Kit.Show(_conflict, conflict);
        if (conflict) AdminSettingsUi.UpdateLiveText(_conflictText, _controller.ConflictText);
        _reload.IsEnabled = !_controller.IsBusy && !_controller.PickingImage;
        Kit.Show(_uncertain, _controller.CreationUncertain);
        _checkList.IsEnabled = _controller.CreationCheck != "";
        PageUi.Say(_matches, _controller.CreationCheck == "" ? Text.T("common.loading") : _controller.CreationCheck);
        Kit.Show(_checkedList, _controller.CreationChecked);

        var reloaded = conflict ? null : _controller.Reloaded;
        Kit.Show(_reloaded, reloaded != null);
        PageUi.Say(_updated, reloaded?.Updated);
        PageUi.Say(_kept, reloaded?.Kept);
        PageUi.Say(_overwrites, reloaded?.Overwrites);

        var error = _controller.WriteError;
        Kit.Show(_error, error != null);
        AdminSettingsUi.UpdateLiveText(_errorText, error?.Text ?? "");
        var key = string.Join('\n', (error?.Others ?? []).Select(other => other.Member + "\t" + other.Detail));
        if (key != _othersKey)
        {
            _othersKey = key;
            _others.Children.Clear();
            foreach (var (member, detail) in error?.Others ?? [])
            {
                var line = Kit.Text("");
                line.Foreground = Ui.Solid(Ui.Destructive);
                line.Margin = new(8, 0, 0, 0);
                line.Inlines.Add(new Run { Text = "\u2022 " });
                line.Inlines.Add(new Run { Text = member, FontFamily = Ui.Mono, FontSize = 12 });
                line.Inlines.Add(new Run { Text = " " + detail });
                _others.Children.Add(line);
            }
        }
        Kit.Show(_others, key.Length > 0);

        var warnings = _controller.Warnings;
        Kit.Show(_warnings, warnings.Count > 0);
        key = string.Join('\n', warnings);
        if (key == _warningsKey) return;
        _warningsKey = key;
        _warningLines.Children.Clear();
        foreach (var warning in warnings) _warningLines.Children.Add(Kit.Text(warning));
    }
}

/// <summary>Which channel collections list the channel (WebUI <c>ChannelCollectionsPanel.tsx</c>). Each has a row that stays for as long as it is offered.</summary>
internal sealed class AdminTvChannelPageCollections
{
    private const string Href = "/admin/tv/collections";

    private readonly AdminTvChannelPageController _controller;
    private readonly TextBlock _state = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvChannelPageCollectionsState"));
    private readonly TextBlock _problem = PageUi.Problem("TvChannelPageCollectionsError");
    private readonly StackPanel _list = new() { Spacing = 8 };
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);

    internal AdminTvChannelPageSection Section { get; }

    internal AdminTvChannelPageCollections(IAdminTvChannelPageHost host, AdminTvChannelPageController controller, AdminTvChannelPageCover cover, string? expected)
    {
        _controller = controller;
        var help = Kit.Text("", 13, muted: true);
        help.Inlines.Add(new Run { Text = Text.T("builder.memberships.groupHelp") + "  " });
        var manage = new Run { Text = Text.T("builder.memberships.manage") };
        if (host.CanOpen(Href))
        {
            var link = new Hyperlink { Foreground = Kit.Ink, UnderlineStyle = UnderlineStyle.Single, Inlines = { manage } };
            link.Click += (_, _) => host.Open(Href);
            help.Inlines.Add(link);
        }
        else help.Inlines.Add(manage);
        help.Margin = new(0, 8, 0, 16);
        AutomationProperties.SetName(_list, Text.T("builder.memberships.groupTitle"));
        _problem.Margin = new(0, 8, 0, 0);
        Section = new(Text.T("builder.memberships.groupTitle"), "TvChannelPageCollections",
            new StackPanel { Children = { help, _state, PageUi.UpTo(576, _list), _problem } }, cover);
        Section.Show(expected ?? Text.T("builder.memberships.inNone"), refused: false);
        Section.Opened = Draw;
    }

    internal void Draw()
    {
        Section.Show(_controller.MembershipsSummary, _controller.CollectionsError != null);
        PageUi.Say(_problem, _controller.CollectionsError);
        // Its rows are not made before they are looked at.
        if (!Section.IsOpen) return;
        var failed = _controller.CollectionsFailed;
        var rows = failed || _controller.CollectionsLoading ? [] : _controller.Memberships;
        PageUi.Say(_state, failed ? Text.T("builder.memberships.loadFailed") : _controller.CollectionsLoading ? Text.T("common.loading")
            : rows.Count == 0 ? Text.T("builder.memberships.noGroups") : null);
        _state.Foreground = failed ? Ui.Solid(Ui.Destructive) : Kit.Muted;
        var listed = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _rows.Keys.Where(id => !listed.Contains(id)).ToArray())
        {
            _list.Children.Remove(_rows[gone].Root);
            _rows.Remove(gone);
        }
        for (var at = 0; at < rows.Count; at++)
        {
            if (!_rows.TryGetValue(rows[at].Id, out var view)) _list.Children.Insert(at, (_rows[rows[at].Id] = view = new(_controller, rows[at].Id)).Root);
            else if (_list.Children.IndexOf(view.Root) != at)
            {
                _list.Children.Remove(view.Root);
                _list.Children.Insert(at, view.Root);
            }
            view.Show(rows[at], _controller.CanEdit);
        }
    }

    private sealed class Row
    {
        private readonly CheckBox _box;
        private readonly TextBlock _name = Kit.Text("", wrap: false, medium: true), _count = Kit.Text("", 12, muted: true, wrap: false);
        private readonly StackPanel _badges = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        private string _badgesKey = "";
        private bool _ticked;

        internal Border Root { get; }

        internal Row(AdminTvChannelPageController controller, string id)
        {
            _name.TextReadingOrder = TextReadingOrder.DetectFromContent;
            // The badges move under a name they leave too little room for.
            var line = new AdminTvChannelPageEnds(new StackPanel { Children = { _name, _count } }, _badges, 12, 6);
            _box = new CheckBox
            {
                Content = line, MinWidth = 0, MinHeight = 44, Padding = new(8, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
            };
            _box.Click += (_, _) =>
            {
                var on = _box.IsChecked == true;
                if (on == _ticked) return;
                _ticked = on;
                controller.SetMembership(id, on);
            };
            AutomationProperties.SetAutomationId(_box, "TvChannelPageCollection_" + id);
            Root = new Border { Child = _box, Padding = new(14, 0, 14, 0), CornerRadius = new(Kit.RadiusXl), BorderThickness = new(1), BorderBrush = Kit.Line, Background = Kit.Clear };
            Root.PointerEntered += (_, _) => { if (_box.IsEnabled) Root.Background = Ui.Brush("SurfaceHoverBrush"); };
            Root.PointerExited += (_, _) => Root.Background = Kit.Clear;
        }

        internal void Show(AdminTvMembershipRow row, bool enabled)
        {
            Kit.SetText(_name, row.Name);
            Kit.Show(_count, row.Channels != null);
            Kit.SetText(_count, row.Channels ?? "");
            var key = row.Synced + "\n" + row.Visibility + "\n" + row.Everyone;
            if (key != _badgesKey)
            {
                _badgesKey = key;
                _badges.Children.Clear();
                if (row.Synced != null) _badges.Children.Add(Kit.Badge(Kit.Text(row.Synced, 12)));
                if (row.Visibility != null) _badges.Children.Add(Kit.Badge(Kit.Text(row.Visibility, 12), row.Everyone ? "secondary" : "outline"));
                AutomationProperties.SetHelpText(_box, string.Join(", ", new[] { row.Channels, row.Synced, row.Visibility }.Where(text => text != null)));
            }
            AutomationProperties.SetName(_box, row.Name);
            _ticked = row.Ticked;
            if (_box.IsChecked != row.Ticked) _box.IsChecked = row.Ticked;
            _box.IsEnabled = enabled && row.Synced == null;
            Root.Opacity = row.Synced != null ? .8 : 1;
        }
    }
}

/// <summary>The channel's color, as swatches (WebUI <c>ChannelColorPicker</c>): one choice, moved with the arrow keys.</summary>
internal sealed class AdminTvChannelPageColors : StackPanel
{
    private static readonly Lazy<ControlTemplate> Shape = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
            <Grid x:Name="Root">
                <VisualStateManager.VisualStateGroups>
                    <VisualStateGroup x:Name="CommonStates">
                        <VisualState x:Name="Normal" /><VisualState x:Name="PointerOver" /><VisualState x:Name="Pressed" />
                        <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Root.Opacity" Value="0.5" /></VisualState.Setters></VisualState>
                    </VisualStateGroup>
                    <VisualStateGroup x:Name="CheckStates">
                        <VisualState x:Name="Checked"><VisualState.Setters><Setter Target="Ring.Opacity" Value="1" /></VisualState.Setters></VisualState>
                        <VisualState x:Name="Unchecked" /><VisualState x:Name="Indeterminate" />
                    </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border x:Name="Ring" Opacity="0" Margin="-4" CornerRadius="16" BorderThickness="2" BorderBrush="{ThemeResource PrimaryTextBrush}" />
                <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="1" CornerRadius="12" />
                <ContentPresenter Content="{TemplateBinding Content}" HorizontalAlignment="Center" VerticalAlignment="Center" />
            </Grid>
        </ControlTemplate>
        """));

    private readonly List<(string Color, RadioButton Swatch, Viewbox? Check)> _swatches = [];
    private readonly TextBlock _problem = PageUi.Problem("TvChannelPageColorError");
    private readonly Action<string> _chosen;
    private string? _shown;

    internal AdminTvChannelPageColors(Action<string> chosen, FrameworkElement? below = null)
    {
        _chosen = chosen;
        Spacing = 8;
        var group = "TvChannelPageColor" + Guid.NewGuid().ToString("N");
        // Room for the ring around the first and the last of a row.
        var row = new LogsWrapPanel { Spacing = 8, RowSpacing = 8, Margin = new(0, 2, 0, 2) };
        foreach (var color in AdminTvChannelDraft.Colors.Prepend(""))
        {
            var name = AdminTvChannelDraft.ColorText(color);
            var fill = AdminTvChannelTile.Fill(color);
            Viewbox? check = null;
            if (color.Length > 0)
            {
                check = Kit.Icon("check", 16, Ui.Solid(Microsoft.UI.Colors.White));
                check.Opacity = 0;
            }
            var swatch = Kit.Named(new RadioButton
            {
                Template = Shape.Value, GroupName = group, MinWidth = 0, MinHeight = 0, Width = 36, Height = 36, Padding = new(0), UseSystemFocusVisuals = true, FocusVisualMargin = new(-5),
                CornerRadius = new(Kit.RadiusLg), Content = check ?? PageUi.Icon("ban", 16, Kit.Muted), IsTabStop = false,
                Background = fill is { } tile ? new SolidColorBrush(AdminTvChannelTile.ColorOf(tile.Tile)) : Ui.Brush("SecondaryBackgroundBrush"),
                BorderBrush = fill is not { } edged ? Kit.Line : edged.Edge is { } edge ? Ui.Solid(AdminTvChannelTile.ColorOf(edge), .65) : Kit.Clear,
            }, "TvChannelPageColor_" + (color.Length > 0 ? color : "none"), name);
            Kit.SetTip(swatch, name);
            swatch.Click += (_, _) => Pick(color);
            var at = _swatches.Count;
            swatch.PreviewKeyDown += (_, args) =>
            {
                var step = args.Key switch
                {
                    VirtualKey.Left or VirtualKey.GamepadDPadLeft => FlowDirection == FlowDirection.RightToLeft ? 1 : -1,
                    VirtualKey.Right or VirtualKey.GamepadDPadRight => FlowDirection == FlowDirection.RightToLeft ? -1 : 1,
                    VirtualKey.Up => -1, VirtualKey.Down => 1, _ => 0,
                };
                if (step == 0) return;
                args.Handled = true;
                var next = _swatches[(at + step + _swatches.Count) % _swatches.Count];
                Pick(next.Color);
                next.Swatch.Focus(FocusState.Keyboard);
            };
            _swatches.Add((color, swatch, check));
            row.Children.Add(swatch);
        }
        Children.Add(PageUi.Label(Text.T("channels.field.color")));
        Children.Add(row);
        Children.Add(Kit.Text(Text.T("channels.field.colorHelp"), 12, muted: true));
        Children.Add(_problem);
        if (below != null) Children.Add(below);
        Mark("");
    }

    private void Pick(string color)
    {
        Mark(color);
        _chosen(color);
    }

    private void Mark(string color)
    {
        if (_shown == color) return;
        _shown = color;
        foreach (var (value, swatch, check) in _swatches)
        {
            var on = value == color;
            if (swatch.IsChecked != on) swatch.IsChecked = on;
            // One stop for the Tab key: the chosen one.
            swatch.IsTabStop = on;
            if (check != null) check.Opacity = on ? 1 : 0;
        }
    }

    internal void Show(string color, string? problem, bool enabled)
    {
        Mark(color);
        PageUi.Say(_problem, problem);
        foreach (var (_, swatch, _) in _swatches) if (swatch.IsEnabled != enabled) swatch.IsEnabled = enabled;
    }

    internal void Fit(double window)
    {
        var side = window < PageUi.Wide ? 44d : 36d;
        foreach (var (_, swatch, _) in _swatches) swatch.Width = swatch.Height = side;
    }
}

/// <summary>
/// The channel's logo, staged like every other field (WebUI <c>ChannelLogoField</c>): a new image shows on the channel's color at once, and is sent
/// when the page is saved.
/// </summary>
internal sealed class AdminTvChannelPageLogo : Grid
{
    private readonly AdminTvChannelPageController _controller;
    private readonly AdminTvChannelTile _tile;
    private readonly StackPanel _texts = new() { Spacing = 10 };
    private readonly TextBlock _status = Kit.Polite(Kit.Named(Kit.Text(""), "TvChannelPageLogoStatus"));
    private readonly TextBlock _problem = PageUi.Problem("TvChannelPageLogoError");
    private readonly Button _undo, _remove;
    private bool? _beside;

    internal Button Choose { get; }

    internal AdminTvChannelPageLogo(IAdminTvChannelPageHost host, AdminTvChannelPageController controller, AdminTvChannelPageTouch touch)
    {
        _controller = controller;
        ColumnSpacing = RowSpacing = 16;
        _tile = new(80, 80, Kit.Radius2Xl, 24, () => host.Logos) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetAutomationId(_tile, "TvChannelPageLogoTile");
        Choose = touch.Add(PageUi.Action(Text.T("channels.logo.choose"), "TvChannelPageLogoChoose", "image-up"));
        Choose.Click += (_, _) => host.Choose(AdminTvChannelImage.Logo);
        _undo = touch.Add(Kit.Action(Text.T("builder.identity.logoUndo"), "TvChannelPageLogoUndo", style: "GhostButtonStyle"));
        _undo.Click += (_, _) => { controller.SetLogo(AdminTvLogoDraft.Keep); Choose.Focus(FocusState.Programmatic); };
        _remove = touch.Add(PageUi.Action(controller.RemoveLogoLabel, "TvChannelPageLogoRemove", "trash-2", "GhostButtonStyle"));
        _remove.Click += (_, _) => { controller.SetLogo(AdminTvLogoDraft.Remove); Choose.Focus(FocusState.Programmatic); };
        _status.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _texts.Children.Add(PageUi.Label(Text.T("channels.logo.title")));
        _texts.Children.Add(_status);
        _texts.Children.Add(new LogsWrapPanel { Spacing = 8, RowSpacing = 8, Children = { Choose, _undo, _remove } });
        _texts.Children.Add(Kit.Text(Text.T("builder.identity.logoHelp"), 12, muted: true));
        _texts.Children.Add(_problem);
        Children.Add(_tile);
        Children.Add(_texts);
        Fit(PageUi.Wide);
    }

    internal void Draw()
    {
        var shown = _controller.LogoShown;
        _tile.Show(_controller.Details.Name.Trim() is { Length: > 0 } name ? name : "?", _controller.Details.Color, shown.Url, shown.File);
        AdminSettingsUi.UpdateLiveText(_status, _controller.LogoStatus);
        PageUi.ShowPart(_undo, _controller.Logo.IsStaged);
        PageUi.ShowPart(_remove, _controller.CanRemoveLogo);
        PageUi.Relabel(_remove, _controller.RemoveLogoLabel, "trash-2");
        Choose.IsEnabled = _undo.IsEnabled = _remove.IsEnabled = _controller.CanEdit && !_controller.PickingImage;
        PageUi.Say(_problem, _controller.LogoProblem);
        AutomationProperties.SetHelpText(Choose, _controller.LogoProblem ?? "");
    }

    internal void Fit(double window)
    {
        var beside = window >= PageUi.Small;
        if (_beside == beside) return;
        _beside = beside;
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        if (beside)
        {
            ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        else for (var at = 0; at < 2; at++) RowDefinitions.Add(new() { Height = GridLength.Auto });
        SetColumn(_texts, beside ? 1 : 0);
        SetRow(_texts, beside ? 0 : 1);
    }
}
