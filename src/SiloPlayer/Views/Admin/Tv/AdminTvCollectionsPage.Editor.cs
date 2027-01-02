using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The page of one collection (WebUI <c>AdminTvCollectionDetail.tsx</c>, <c>LoadedRecord.tsx</c>): its details, how it looks to viewers, what it holds
/// (<c>.Contents.cs</c>), who has access (<c>.Reach.cs</c>), who it is granted to (<c>.Grants.cs</c>) and the bar that saves all of it.
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    /// <summary>The preview stays at the top of a window at least this high, this far from its edge.</summary>
    private const double PinFrom = 640, PinAt = 8;

    private AdminTvCollectionSaveBar? _saveBar;
    /// <summary>The preview over the page, once its place in it is scrolled past.</summary>
    private AdminTvCollectionPreviewView? _pinned;
    private AdminTvCollectionPreviewView _preview = null!;
    private AdminTvCollectionCard _details = null!;
    private StackPanel _editorParts = null!, _unavailable = null!, _conflict = null!, _writeOthers = null!, _reloadedTexts = null!, _writeErrorBox = null!;
    private Grid _unavailableIcon = null!, _detailFields = null!;
    private TextBlock _unavailableTitle = null!, _unavailableText = null!, _heading = null!, _writeError = null!, _nameError = null!, _orderError = null!;
    private Border _headingBar = null!, _reloaded = null!, _nameBar = null!, _orderBar = null!;
    private Button _unavailableRetry = null!, _unavailableAll = null!, _delete = null!, _reload = null!;
    private TextBox _name = null!;
    private AdminTvSelect _order = null!;
    /// <summary>The two choices of the guide filter.</summary>
    private RadioButton _guideShown = null!, _guideGranted = null!;
    private AdminTvCollectionReloaded? _reloadedShown;
    private AdminTvCollectionWriteError? _writeErrorShown;
    private string? _title;
    private bool _writingName;
    private bool? _fieldsBeside;
    private AdminTvCollectionFocus? _focusAfterDialog;

    private void BuildEditor()
    {
        _content.Padding = new(0, 0, 0, AdminTvCollectionSaveBar.Room);
        (_reloadedShown, _writeErrorShown, _fieldsBeside) = (null, null, null);
        BuildUnavailable();
        _editorParts = new StackPanel { Spacing = 24 };

        var backLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Kit.Icon("arrow-left", 16), Kit.Text(Text.T("collections.all"), wrap: false, medium: true) } };
        var back = _touch.Add(Kit.Action("", "TvCollectionBack", style: "GhostButtonStyle"));
        back.Content = backLabel;
        back.Padding = new(10, 0, 10, 0);
        back.Margin = new(-8, 0, 0, 0);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(back, Text.T("collections.all"));
        back.Click += (_, _) => Go(AdminTvCollectionLinks.List);
        _editorParts.Children.Add(back);

        _delete = _touch.Add(Kit.Action(Text.T("collections.delete"), "TvCollectionDelete", "trash-2", height: 36));
        _delete.Click += (_, _) => _editor?.AskDelete();
        // What the list knows of it is its title until it is read.
        var known = CollectionId is { } id ? _store.Known(id) : null;
        var header = new LogsPageHeader(known?.Name ?? "", "", _delete);
        var titles = (StackPanel)header.Children[0];
        _heading = TvUi.FromContent((TextBlock)titles.Children[0]);
        Kit.Named(_heading, "TvCollectionTitle");
        titles.Children.RemoveAt(0);
        _headingBar = Kit.Decorative(AdminSettingsUi.Skeleton(28, 240));
        _headingBar.VerticalAlignment = VerticalAlignment.Center;
        titles.Children.Add(new Grid { MinHeight = 37, Children = { _heading, _headingBar } });
        _editorParts.Children.Add(header);

        BuildNotices();
        BuildDetails();
        _preview = new(this, _touch, "TvCollectionPreview");
        _editorParts.Children.Add(_preview.Root);
        BuildContents(known);
        BuildReach();
        BuildPermissions();
        _content.Children.Add(_editorParts);
        _content.Children.Add(_unavailable);

        _saveBar = new(_touch, () => _editor?.Discard(), () => _ = _editor?.SaveAsync());
        _root.Children.Add(_saveBar.Root);
        _root.Children.Add(_dragLayer);
        _scroll.ViewChanged -= OnScrolled;
        _scroll.ViewChanged += OnScrolled;
        _body.BringIntoViewRequested -= OnBringIntoView;
        _body.BringIntoViewRequested += OnBringIntoView;
    }

    private void BuildUnavailable()
    {
        _unavailableTitle = Kit.Named(Kit.Text("", 24), "TvCollectionUnavailable");
        _unavailableTitle.FontWeight = FontWeights.SemiBold;
        _unavailableTitle.LineHeight = 32;
        AutomationProperties.SetHeadingLevel(_unavailableTitle, AutomationHeadingLevel.Level1);
        _unavailableText = Kit.Text("", muted: true);
        _unavailableText.MaxWidth = 448;
        AutomationProperties.SetLiveSetting(_unavailableText, AutomationLiveSetting.Assertive);
        foreach (var text in new[] { _unavailableTitle, _unavailableText })
        {
            text.TextAlignment = TextAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
        }
        _unavailableIcon = new Grid { HorizontalAlignment = HorizontalAlignment.Center, Opacity = .5 };
        _unavailableRetry = _touch.Add(Kit.Action(Text.T("common.tryAgain"), "TvCollectionLoadRetry", style: "AccentButtonStyle", height: 36));
        _unavailableRetry.Click += (_, _) => _ = _editor?.RetryLoadAsync();
        _unavailableAll = _touch.Add(Kit.Action(Text.T("collections.all"), "TvCollectionAll", height: 36));
        _unavailableAll.Click += (_, _) => Go(AdminTvCollectionLinks.List);
        foreach (var button in new[] { _unavailableRetry, _unavailableAll }) button.HorizontalAlignment = HorizontalAlignment.Center;
        _unavailable = new StackPanel
        {
            Spacing = 24, Padding = new(0, 64, 0, 64), Visibility = Visibility.Collapsed,
            Children = { _unavailableIcon, new StackPanel { Spacing = 8, Children = { _unavailableTitle, _unavailableText } }, _unavailableRetry, _unavailableAll },
        };
    }

    private void BuildNotices()
    {
        var text = Kit.Named(Kit.Text(Text.T("conflict.collection")), "TvCollectionConflict");
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        _reload = _touch.Add(Kit.Action(Text.T("web.admin.common.editorConflict.reload"), "TvCollectionReload"));
        _reload.HorizontalAlignment = HorizontalAlignment.Left;
        _reload.Click += (_, _) => _ = _editor?.ReloadAsync();
        _conflict = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed, Children = { text, _reload } };

        _reloadedTexts = new StackPanel { Spacing = 4 };
        _reloaded = Kit.Polite(Kit.Named(Kit.Subtle(_reloadedTexts), "TvCollectionReloaded"));
        Kit.Show(_reloaded, false);

        _writeError = TvUi.Problem("TvCollectionWriteError");
        _writeOthers = new StackPanel { Spacing = 4, Padding = new(20, 0, 0, 0) };
        _writeErrorBox = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed, Children = { _writeError, _writeOthers } };
        foreach (var notice in new FrameworkElement[] { _conflict, _reloaded, _writeErrorBox }) _editorParts.Children.Add(notice);
    }

    private void BuildDetails()
    {
        _details = new(Text.T("collections.detailsTitle"), "TvCollectionDetails");
        _name = _touch.Add(AdminSettingsUi.UseInputEdge(LogsNativeUi.Input("", "TvCollectionName", double.NaN)));
        _name.MinWidth = 0;
        _name.MaxLength = AdminTvCollectionsApi.NameLength;
        _name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AutomationProperties.SetName(_name, Text.T("collections.field.name"));
        // It is raised inside the assignment, so what the page puts in the box is told apart from typing.
        _name.TextChanging += (_, args) => { if (!_writingName && args.IsContentChanging) _editor?.SetName(_name.Text); };
        _order = new("TvCollectionOrder", Text.T("collections.field.order"), 256);
        _touch.Add(AdminSettingsUi.UseInputEdge(_order.Box));
        _order.Chosen += order => _editor?.SetOrder(order);
        _nameError = TvUi.Problem("TvCollectionNameError", 12);
        _orderError = TvUi.Problem("TvCollectionOrderError", 12);
        var name = TvUi.Field(Text.T("collections.field.name"), Covered(_name, out _nameBar));
        name.Children.Add(_nameError);
        var order = TvUi.Field(Text.T("collections.field.order"), Covered(_order.Box, out _orderBar));
        order.Children.Add(_orderError);
        order.Width = 256;
        order.HorizontalAlignment = HorizontalAlignment.Left;
        _detailFields = new Grid { ColumnSpacing = 16, RowSpacing = 16, Children = { name, order } };
        _details.Parts.Add(new StackPanel { Spacing = 16, Children = { _detailFields, BuildGuideFilter() } });
        _editorParts.Children.Add(_details.Root);

        static Grid Covered(FrameworkElement control, out Border bar)
        {
            bar = Kit.Decorative(AdminSettingsUi.Skeleton(double.NaN));
            bar.VerticalAlignment = VerticalAlignment.Stretch;
            return new Grid { Children = { control, bar } };
        }
    }

    /// <summary>Which profiles the collection is a guide filter for (WebUI <c>GuideFilterField.tsx</c>). All it says is there before the collection is.</summary>
    private StackPanel BuildGuideFilter()
    {
        // Groups of one name span the whole window, dialogs too.
        var group = "TvCollectionGuide" + Guid.NewGuid().ToString("N");
        _guideShown = Choice("collections.filter.show", "collections.filter.showHelp", "everyone", true);
        _guideGranted = Choice("collections.create.visibility.grantedOnly", "collections.filter.grantedHelp", "chosen", false);
        var legend = Text.T("collections.filter.title");
        return Kit.Named(new StackPanel { Spacing = 8, Children = { Kit.Text(legend, medium: true), Kit.Text(Text.T("collections.filter.help"), 12, muted: true), _guideShown, _guideGranted } },
            "TvCollectionGuide", legend);

        RadioButton Choice(string label, string help, string id, bool shown)
        {
            var words = Kit.Text(Text.T(label), medium: true);
            var sentence = Kit.Text(Text.T(help), 12, muted: true);
            var choice = new RadioButton
            {
                Content = new StackPanel { Children = { words, sentence } }, GroupName = group, MinWidth = 0, Padding = new(8, 6, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Top, IsEnabled = false,
            };
            AutomationProperties.SetHelpText(choice, sentence.Text);
            choice.Checked += (_, _) => _editor?.SetDefaultVisible(shown);
            return Kit.Named(choice, "TvCollectionGuide_" + id, words.Text);
        }
    }

    // --- Layout -------------------------------------------------------------------------------

    private void FitEditor(double window)
    {
        _details.Fit(window);
        var beside = window >= TvUi.Small;
        if (beside != _fieldsBeside)
        {
            _fieldsBeside = beside;
            _detailFields.ColumnDefinitions.Clear();
            _detailFields.RowDefinitions.Clear();
            if (beside)
            {
                _detailFields.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = 448 });
                _detailFields.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                _detailFields.ColumnDefinitions.Add(new() { Width = new(.001, GridUnitType.Star) });
            }
            else for (var at = 0; at < 2; at++) _detailFields.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)_detailFields.Children[1], beside ? 1 : 0);
            Grid.SetRow((FrameworkElement)_detailFields.Children[1], beside ? 0 : 1);
        }
        _preview.Fit(window);
        FitContents(window);
        FitPermissions(window);
        _saveBar?.Fit(_body.Margin, window);
        PinPreview();
    }

    // --- The preview at the top of the window ------------------------------------------------------

    private bool Pins => _window >= TvUi.Wide && ActualHeight > PinFrom && IsDrawn && _editorParts.Visibility == Visibility.Visible;

    private void OnScrolled(object? sender, ScrollViewerViewChangedEventArgs args) => PinPreview();

    /// <summary>
    /// The preview scrolls with the page to the top of the window and stays there. What stays is a second view of it over the page, which stands still
    /// while the page scrolls under it: one that was moved against the scrolling would tremble.
    /// </summary>
    private void PinPreview()
    {
        if (_editor is not { } editor) return;
        var pinned = false;
        if (Pins && _preview.Root.IsLoaded)
        {
            var place = _preview.Root.TransformToVisual(_body).TransformPoint(new(0, 0)).Y;
            pinned = _scroll.VerticalOffset > place - PinAt;
            if (_pinned == null)
            {
                _pinned = new(this, _touch, "TvCollectionPinnedPreview");
                _pinned.Root.VerticalAlignment = VerticalAlignment.Top;
                _root.Children.Insert(1, _pinned.Root);
                Kit.Show(_pinned.Root, false);
                // It has its cards before it is needed.
                _pinned.Fit(_window);
                _pinned.Draw(editor, _logos);
            }
            var margin = new Thickness(_body.Margin.Left, PinAt, _body.Margin.Right, 0);
            if (_pinned.Root.Margin != margin) _pinned.Root.Margin = margin;
            if (_pinned.Root.MaxWidth != _body.MaxWidth) _pinned.Root.MaxWidth = _body.MaxWidth;
        }
        if (_pinned == null || pinned == (_pinned.Root.Visibility == Visibility.Visible)) return;
        if (pinned)
        {
            _pinned.Fit(_window);
            _pinned.Draw(editor, _logos);
        }
        Kit.Show(_pinned.Root, pinned);
        // Its place in the page is empty meanwhile, as that of something that sticks to the top is.
        _preview.Root.Opacity = pinned ? 0 : 1;
        // Both show the same part of the row.
        var (from, to) = pinned ? (_preview, _pinned) : (_pinned, _preview);
        if (from.Offset == to.Offset) return;
        to.Root.UpdateLayout();
        to.ScrollTo(from.Offset);
    }

    /// <summary>What the keyboard goes to is not left under the preview at the top or the bar at the foot.</summary>
    private void OnBringIntoView(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        var over = Pins && args.TargetElement != _preview.Root ? _preview.Root.ActualHeight + 2 * PinAt : 0;
        var under = _saveBar is { Root.Visibility: Visibility.Visible } ? 80d : 16d;
        var target = args.TargetRect;
        args.TargetRect = new(target.X, target.Y - over, target.Width, target.Height + over + under);
    }

    /// <summary>The wheel over a row that scrolls sideways goes on to the page.</summary>
    internal void PassWheel(UIElement over, PointerRoutedEventArgs args)
    {
        var properties = args.GetCurrentPoint(over).Properties;
        if (args.Handled || properties.IsHorizontalMouseWheel || args.KeyModifiers != Windows.System.VirtualKeyModifiers.None || properties.MouseWheelDelta == 0) return;
        args.Handled = true;
        if (!SmoothWheelScrolling.Notch(_scroll, -properties.MouseWheelDelta / 120d))
            _scroll.ChangeView(null, _scroll.VerticalOffset - properties.MouseWheelDelta, null, disableAnimation: true);
    }

    // --- Drawing ---------------------------------------------------------------------------------

    private void DrawEditor(AdminTvCollectionEditorController editor)
    {
        var state = editor.State;
        var unavailable = state is AdminTvCollectionState.NotFound or AdminTvCollectionState.Failed;
        Kit.Show(_editorParts, !unavailable);
        Kit.Show(_unavailable, unavailable);
        if (unavailable) DrawUnavailable(editor);
        var ready = state == AdminTvCollectionState.Ready;
        if (state == AdminTvCollectionState.Loading) Announce(Text.T("collections.loadingOne"));
        IsDrawn = ready || unavailable;

        var record = editor.Record;
        if (record != null)
        {
            Kit.SetText(_heading, record.Name);
            if (_title != record.Name && IsLoaded)
            {
                _title = record.Name;
                App.MainWindowInstance?.SetDynamicTitle(_title);
            }
        }
        Kit.Show(_headingBar, _heading.Text.Length == 0);
        _delete.IsEnabled = _guideShown.IsEnabled = _guideGranted.IsEnabled = editor.CanEdit;
        foreach (var bar in new[] { _nameBar, _orderBar }) Kit.Show(bar, !ready);
        DrawContents(editor);
        if (!ready)
        {
            _preview.Draw(editor, _logos);
            Kit.Show(_reachPanel, false);
            Kit.Show(_permissionsPanel, false);
            _saveBar?.Draw(editor);
            return;
        }

        DrawNotices(editor);
        if (_name.Text != editor.Details.Name)
        {
            _writingName = true;
            try { _name.Text = editor.Details.Name; }
            finally { _writingName = false; }
        }
        _name.IsEnabled = _order.Box.IsEnabled = editor.CanEdit;
        _order.Set([.. AdminTvCollectionDetails.Orders.Select(order => (order, editor.OrderText(order)))], editor.Details.Order);
        SayField(_name, _nameError, editor.NameError);
        SayField(_order.Box, _orderError, editor.OrderError);
        // Setting one the way it is already raises nothing.
        var guide = editor.Details.DefaultVisible ? _guideShown : _guideGranted;
        if (guide.IsChecked != true) guide.IsChecked = true;
        _preview.Draw(editor, _logos);
        PinPreview();
        if (_pinned is { Root.Visibility: Visibility.Visible }) _pinned.Draw(editor, _logos);
        Kit.Show(_reachPanel, true);
        Kit.Show(_permissionsPanel, true);
        DrawReach(editor);
        DrawPermissions(editor);
        _saveBar?.Draw(editor);
        if (editor is { IsDeleted: true, IsDeleting: false } && _dialog == null) LeaveDeleted();
    }

    private static void SayField(Control control, TextBlock problem, string text)
    {
        TvUi.Say(problem, text);
        if (AutomationProperties.GetHelpText(control) == text) return;
        AutomationProperties.SetHelpText(control, text);
        control.BorderBrush = text.Length > 0 ? Ui.Solid(Ui.Destructive) : Ui.Brush("InputBorderBrush");
    }

    private void DrawUnavailable(AdminTvCollectionEditorController editor)
    {
        var missing = editor.State == AdminTvCollectionState.NotFound;
        Kit.SetText(_unavailableTitle, Text.T(missing ? "collections.notFoundTitle" : "collections.loadFailedTitle"));
        AdminSettingsUi.UpdateLiveText(_unavailableText, missing ? Text.T("collections.notFoundDescription") : editor.LoadError);
        _unavailableIcon.Children.Clear();
        _unavailableIcon.Children.Add(Kit.Decorative(TvUi.Icon(missing ? "search-x" : "circle-alert", 40, Kit.Muted)));
        Kit.Show(_unavailableRetry, !missing);
        Kit.Show(_unavailableAll, missing);
    }

    private void DrawNotices(AdminTvCollectionEditorController editor)
    {
        Kit.Show(_conflict, editor.HasConflict);
        _reload.IsEnabled = editor.CanReload;

        var reloaded = editor.HasConflict ? null : editor.Reloaded;
        Kit.Show(_reloaded, reloaded != null);
        if (reloaded != _reloadedShown)
        {
            _reloadedShown = reloaded;
            _reloadedTexts.Children.Clear();
            if (reloaded != null)
            {
                _reloadedTexts.Children.Add(Kit.Text(reloaded.Updated));
                if (reloaded.Kept != null) _reloadedTexts.Children.Add(Kit.Text(reloaded.Kept));
                if (reloaded.Overwrites != null)
                {
                    var warning = Kit.Text(reloaded.Overwrites);
                    warning.Foreground = Ui.Brush("WarningLabelBrush");
                    _reloadedTexts.Children.Add(warning);
                }
                Announce(string.Join(" ", new[] { reloaded.Updated, reloaded.Kept, reloaded.Overwrites }.OfType<string>()));
            }
        }

        var error = editor.WriteError;
        Kit.Show(_writeErrorBox, error != null);
        TvUi.Say(_writeError, error?.Text);
        if (error?.Text == _writeErrorShown?.Text && (error?.Others ?? []).SequenceEqual(_writeErrorShown?.Others ?? [])) return;
        _writeErrorShown = error;
        _writeOthers.Children.Clear();
        foreach (var (member, detail) in error?.Others ?? [])
        {
            var line = Kit.Text(member + " " + detail);
            line.Foreground = Ui.Solid(Ui.Destructive);
            _writeOthers.Children.Add(line);
        }
        Kit.Show(_writeOthers, _writeOthers.Children.Count > 0);
    }

    // --- The keyboard ---------------------------------------------------------------------------------

    private void OnFocusAsked(AdminTvCollectionFocus where) => AfterDraw(() =>
    {
        if (_editor?.State != AdminTvCollectionState.Ready) return;
        // A question over the page has the keyboard: it goes there once that is gone.
        if (_dialog != null) { _focusAfterDialog = where; return; }
        switch (where)
        {
            case AdminTvCollectionFocus.Name: _name.Focus(FocusState.Keyboard); break;
            case AdminTvCollectionFocus.Details: _details.Heading.Take(); break;
            default: _contents.Heading.Take(); break;
        }
    });
}

/// <summary>
/// The first channels of the collection as viewers see it, with the page's edits (WebUI <c>CollectionPreview.tsx</c>). It is as high in every state: a
/// card that nobody sees holds the room.
/// </summary>
internal sealed class AdminTvCollectionPreviewView
{
    private readonly TextBlock _facts = Kit.Polite(Kit.Text("", 12, muted: true));
    private readonly AdminTvCollectionPool<AdminTvCollectionPreviewCard> _cards;
    private readonly AdminTvCollectionPreviewCard _room;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _none = Kit.Text(Text.T("collections.preview.empty"), muted: true);
    private readonly AdminTvCollectionRetry _failed;
    private AdminTvLogos? _logos;
    private double _side = 16, _card = 128;

    internal Border Root { get; }

    internal AdminTvCollectionPreviewView(AdminTvCollectionsPage page, AdminTvCollectionTouch touch, string id)
    {
        Kit.Named(_facts, id + "Facts");
        var title = TvUi.Heading(Text.T("collections.preview.title"), 16, AutomationHeadingLevel.Level2);
        var head = new LogsWrapPanel { Spacing = 12, RowSpacing = 2, CenterItemsVertically = true, Children = { title, _facts } };
        _cards = new(() => new AdminTvCollectionPreviewCard(() => _logos), () => 0, 8);
        _cards.Root.Orientation = Orientation.Horizontal;
        // The wheel is taken before the row would scroll sideways with it.
        _cards.Root.Background = Kit.Clear;
        _cards.Root.PointerWheelChanged += (sender, args) => page.PassWheel((UIElement)sender, args);
        _scroll = Kit.Named(new ScrollViewer
        {
            Content = _cards.Root, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = true, UseSystemFocusVisuals = true, CornerRadius = new(Kit.RadiusXl),
        }, id + "Channels", Text.T("collections.preview.title"));
        _room = Kit.Decorative(new AdminTvCollectionPreviewCard(() => null) { Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left });
        _none.VerticalAlignment = VerticalAlignment.Top;
        _failed = new(id + "Failed", touch, () => _ = page.Editor?.Preview.RetryAsync(), Text.T("collections.preview.failed"));
        _failed.Root.VerticalAlignment = VerticalAlignment.Top;
        var body = new Grid { Children = { _room, _scroll, _none, _failed.Root } };
        Root = Kit.Named(new Border
        {
            Child = new StackPanel { Spacing = 10, Children = { head, body } }, Padding = new(16, 12, 16, 12), CornerRadius = new(Kit.Radius2Xl), BorderThickness = new(1),
            BorderBrush = Kit.Line, Background = Ui.Brush("PopoverBrush"),
        }, id, Text.T("collections.preview.title"));
        // Over the page it lets nothing through to what is under it.
        Root.PointerWheelChanged += (sender, args) => page.PassWheel((UIElement)sender, args);
    }

    internal double Offset => _scroll.HorizontalOffset;
    internal void ScrollTo(double offset) => _scroll.ChangeView(offset, null, null, disableAnimation: true);

    internal void Fit(double window)
    {
        (_side, _card) = window >= TvUi.Small ? (16, 128) : (12, 112);
        if (Root.Padding.Left != _side) Root.Padding = new(_side, 12, _side, 12);
        _room.Width = _card;
        foreach (var card in _cards.Rows) card.Width = _card;
    }

    internal void Draw(AdminTvCollectionEditorController editor, AdminTvLogos? logos)
    {
        _logos = logos;
        var ready = editor.State == AdminTvCollectionState.Ready;
        var channels = editor.Preview.Channels;
        var failed = ready && editor.Preview.Failed;
        AdminSettingsUi.UpdateLiveText(_facts, ready ? editor.PreviewFacts : "");
        _failed.Show(failed);
        Kit.Show(_none, channels is { Count: 0 });
        Kit.Show(_scroll, !failed && channels is not { Count: 0 });
        AutomationProperties.SetItemStatus(_scroll, channels == null || editor.Preview.IsReading ? Text.T("channels.loading") : "");
        // Cards without a channel stand for those on their way.
        _cards.Show(failed ? 0 : channels?.Count ?? AdminTvCollectionPreview.Size, (card, at) =>
        {
            card.Width = _card;
            card.Show(channels?[at]);
        });
    }
}

/// <summary>One channel of the preview: its tile, its name and its number.</summary>
internal sealed class AdminTvCollectionPreviewCard : Grid
{
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly TextBlock _number = Kit.Text("", 12, muted: true, wrap: false);
    private readonly Border _nameBar = Kit.Decorative(AdminSettingsUi.Skeleton(12, 80)), _numberBar = Kit.Decorative(AdminSettingsUi.Skeleton(10, 24)), _tileBar = Kit.Decorative(AdminSettingsUi.Skeleton(28, 36));

    internal AdminTvCollectionPreviewCard(Func<AdminTvLogos?> logos)
    {
        _tile = new(36, 28, Kit.RadiusMd, 10, logos) { HorizontalAlignment = HorizontalAlignment.Left };
        TvUi.Tabular(_number);
        _tileBar.CornerRadius = new(Kit.RadiusMd);
        foreach (var bar in new[] { _nameBar, _numberBar })
        {
            bar.CornerRadius = new(5);
            bar.VerticalAlignment = VerticalAlignment.Center;
        }
        Width = 128;
        Padding = new(10);
        CornerRadius = new(Kit.RadiusXl);
        BorderThickness = new(1);
        BorderBrush = Kit.Line;
        Children.Add(new StackPanel
        {
            Spacing = 4,
            Children = { new Grid { Children = { _tile, _tileBar } }, new Grid { MinHeight = 20, Children = { _name, _nameBar } }, new Grid { MinHeight = 16, Children = { _number, _numberBar } } },
        });
        Show(null);
    }

    internal void Show(Core.Models.Admin.AdminTvListChannel? channel)
    {
        foreach (var bar in new[] { _nameBar, _numberBar, _tileBar }) Kit.Show(bar, channel == null);
        _tile.Opacity = channel == null ? 0 : 1;
        Kit.SetText(_name, channel?.Name ?? "");
        Kit.SetTip(_name, channel?.Name);
        Kit.SetText(_number, channel == null ? "" : string.IsNullOrEmpty(channel.Number) ? Text.None : channel.Number);
        if (channel != null) _tile.Show(channel);
    }
}
