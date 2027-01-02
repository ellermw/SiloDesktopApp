using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// A new collection: by hand, or from a source group that it follows or starts from (WebUI <c>SetupChoices.tsx</c>, <c>NewCollectionFields.tsx</c>,
/// <c>GroupCollectionDialog.tsx</c>).
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    private OpenDialog ChooseDialog(AdminTvNewCollection creating)
    {
        var manual = Choice("setup.manual", "setup.manualHelp", "list-checks", 0x93C5FD, 0x60A5FA, "TvCollectionsManual", creating.ChooseManual);
        var group = Choice("setup.fromGroup", "setup.groupHelp", "antenna", 0x6EE7B7, 0x34D399, "TvCollectionsFromGroup", creating.ChooseGroup);
        var cancel = CancelButton("TvCollectionsChooseCancel", () => _list?.CloseCreating());
        var dialog = NewDialog(creating.Title, new StackPanel { Spacing = 12, Children = { manual, group, Footer(null, cancel) } }, 512, "TvCollectionsChooseDialog");
        dialog.Opened += (_, _) => manual.Focus(FocusState.Programmatic);
        return new()
        {
            Question = Question.Choose, Dialog = dialog,
            // It has its place until it is known that there is no source.
            Follow = () => { group.IsEnabled = creating.OffersGroup == true; Kit.Show(group, creating.OffersGroup != false); },
            Refuse = () => { _list?.CloseCreating(); return true; },
        };

        static Button Choice(string title, string help, string icon, uint ink, uint ground, string id, Action press)
        {
            static Windows.UI.Color Rgb(uint value) => Windows.UI.Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
            var mark = TvUi.Icon(icon, 20, Ui.Solid(Rgb(ink)));
            mark.HorizontalAlignment = HorizontalAlignment.Center;
            var name = Kit.Text(Text.T(title));
            name.FontWeight = FontWeights.SemiBold;
            var sentence = Kit.Text(Text.T(help), 12, muted: true);
            sentence.LineHeight = 19.5;
            var row = new Grid { ColumnSpacing = 12 };
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
            row.Children.Add(Kit.Decorative(new Border { Child = mark, Width = 40, Height = 40, CornerRadius = new(Kit.RadiusXl), Background = Ui.Solid(Rgb(ground), .15), VerticalAlignment = VerticalAlignment.Center }));
            var words = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { name, sentence } };
            Grid.SetColumn(words, 1);
            row.Children.Add(words);
            var arrow = Kit.Icon("chevron-right", 16, Kit.Muted);
            Grid.SetColumn(arrow, 2);
            row.Children.Add(arrow);
            var card = new Button
            {
                Style = (Style)Application.Current.Resources["OutlineButtonStyle"], Content = row, MinHeight = 0, Padding = new(16), CornerRadius = new(Kit.Radius2Xl), FontWeight = FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetHelpText(card, sentence.Text);
            card.Click += (_, _) => press();
            return Kit.Named(card, id, name.Text);
        }
    }

    // --- Its name, and who sees it or how it follows the group -----------------------------------------

    private OpenDialog MakeDialog(AdminTvNewCollection creating, Question question)
    {
        var fromGroup = question == Question.FromGroup;
        var name = _touch.Add(LogsNativeUi.Input("", "TvCollectionsCreateName", double.NaN));
        name.MinWidth = 0;
        name.MaxLength = AdminTvCollectionsApi.NameLength;
        name.BorderBrush = Ui.Brush("InputBorderBrush");
        name.Text = creating.Name;
        name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AutomationProperties.SetName(name, Text.T("collections.field.name"));
        name.TextChanging += (_, args) => { if (args.IsContentChanging && name.Text != creating.Name) creating.SetName(name.Text); };
        name.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            _ = creating.SubmitAsync();
        };
        var problem = TvUi.Problem("TvCollectionsCreateError");
        var choices = fromGroup
            ? new[] { Choice("live.groupCollection.link", "live.groupCollection.linkHelp", true), Choice("live.groupCollection.copy", "live.groupCollection.copyHelp", false) }
            : [Choice("collections.filter.show", "collections.filter.showHelp", true), Choice("collections.create.visibility.grantedOnly", "collections.filter.grantedHelp", false)];
        var legend = Text.T(fromGroup ? "live.groupCollection.how" : "collections.filter.title");
        var how = Kit.Named(new StackPanel { Spacing = 8, Children = { Kit.Text(legend, medium: true), choices[0], choices[1] } },
            "TvCollectionsCreateChoices", legend);
        if (!fromGroup) how.Children.Insert(1, Kit.Text(Text.T("collections.filter.help"), 12, muted: true));
        var cancel = CancelButton("TvCollectionsCreateCancel", () => _list?.CloseCreating());
        var submit = _touch.Add(Kit.Action(creating.SubmitLabel, "TvCollectionsCreateSubmit", style: "AccentButtonStyle", height: 36));
        submit.Click += (_, _) => _ = creating.SubmitAsync();
        void AskName() => name.Focus(FocusState.Keyboard);
        creating.NameAsked += AskName;
        var content = new StackPanel
        {
            Spacing = 16, Children = { Kit.Text(creating.Description ?? "", muted: true), TvUi.Field(Text.T("collections.field.name"), name), problem, how, Footer(null, cancel, submit) },
        };
        var dialog = NewDialog(creating.Title, content, 448, fromGroup ? "TvCollectionsFromGroupDialog" : "TvCollectionsCreateDialog");
        dialog.Opened += (_, _) => { name.Focus(FocusState.Programmatic); name.Select(name.Text.Length, 0); };
        dialog.Closed += (_, _) => creating.NameAsked -= AskName;
        return new()
        {
            Question = question, Dialog = dialog,
            Follow = () =>
            {
                var working = creating.IsWorking;
                if (name.Text != creating.Name) name.Text = creating.Name;
                var first = fromGroup ? creating.KeepsInSync : creating.Everyone;
                if (choices[first ? 0 : 1].IsChecked != true) choices[first ? 0 : 1].IsChecked = true;
                name.IsEnabled = choices[0].IsEnabled = choices[1].IsEnabled = cancel.IsEnabled = submit.IsEnabled = !working;
                TvUi.Say(problem, creating.Error);
                TvUi.Relabel(submit, creating.SubmitLabel);
            },
            Refuse = () =>
            {
                if (creating.IsWorking) return false;
                _list?.CloseCreating();
                return true;
            },
        };

        RadioButton Choice(string label, string help, bool value)
        {
            var words = Kit.Text(Text.T(label), medium: true);
            var sentence = Kit.Text(Text.T(help), 12, muted: true);
            var choice = new RadioButton
            {
                Content = new StackPanel { Children = { words, sentence } }, GroupName = "TvCollectionsCreate" + question, MinWidth = 0, Padding = new(8, 6, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Top,
            };
            AutomationProperties.SetHelpText(choice, sentence.Text);
            choice.Checked += (_, _) => { if (fromGroup) creating.SetKeepsInSync(value); else creating.SetEveryone(value); };
            return Kit.Named(choice, "TvCollectionsCreate_" + label[(label.LastIndexOf('.') + 1)..], words.Text);
        }
    }

    // --- Which group of which source --------------------------------------------------------------------

    private OpenDialog PickGroupDialog(AdminTvNewCollection creating)
    {
        var source = new AdminTvCollectionPicker("TvCollectionsPickSource", Text.T("access.card.source"), Text.T("access.card.pickSource"), _touch, creating.SetSourceTyped,
            creating.ShowMoreSources, () => _ = _list?.RetryAsync());
        var group = new AdminTvCollectionPicker("TvCollectionsPickGroup", Text.T("access.card.group"), Text.T("access.card.pickGroup"), _touch, creating.Groups.SetTyped,
            () => _ = creating.Groups.ReadMoreAsync(), () => _ = creating.Groups.RetryAsync());
        var go = _touch.Add(Kit.Action(Text.T("setup.fromGroup"), "TvCollectionsPickContinue", style: "AccentButtonStyle", height: 36));
        go.Click += (_, _) => creating.ContinueWithGroup();
        var cancel = CancelButton("TvCollectionsPickCancel", () => _list?.CloseCreating());
        var dialog = NewDialog(creating.Title, new StackPanel { Spacing = 12, Children = { source.Root, group.Root, Footer(null, cancel, go) } }, 512, "TvCollectionsPickDialog");
        dialog.Opened += (_, _) => source.Box.Focus(FocusState.Programmatic);
        return new()
        {
            Question = Question.PickGroup, Dialog = dialog,
            Follow = () =>
            {
                source.Show(creating.Source?.Name, creating.Source?.Id, [.. creating.SourceOptions.Select(row => (row.Id, row.Name, (Func<bool>)(() => creating.PickSource(row))))], false, false, creating.HasMoreSources, false, false, true);
                var groups = creating.Groups;
                // It has its place before there is a source to choose from.
                group.Show(creating.Group?.Name, creating.Group?.Name, groups.Rows == null ? null : [.. groups.Rows.Select(row => (row.Name, row.Name, (Func<bool>)(() => creating.PickGroup(row))))],
                    groups.IsSearching, groups.Failed, groups.HasMore, groups.IsReadingMore, groups.MoreFailed, creating.Source != null);
                go.IsEnabled = creating.Group != null;
            },
            Refuse = () => { _list?.CloseCreating(); return true; },
        };
    }
}

/// <summary>
/// A pick of one of a list that is searched and read a page at a time (WebUI <c>AccessPicker</c>): a box that shows what is picked, and over the page a
/// search with the choices under it.
/// </summary>
internal sealed class AdminTvCollectionPicker
{
    private readonly string _placeholder;
    private readonly Action<string> _typed;
    private readonly TextBlock _value = TvUi.FromContent(Kit.Text("", wrap: false));
    private readonly TextBox _search;
    private readonly AdminTvCollectionList<AdminTvCollectionOption> _options;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _state = Kit.Polite(Kit.Text("", muted: true)), _moreFailed = TvUi.Problem("", 12);
    private readonly AdminTvCollectionRetry _failed;
    private readonly Button _more;
    private readonly Flyout _flyout;

    internal StackPanel Root { get; }
    internal Button Box { get; }

    internal AdminTvCollectionPicker(string id, string label, string placeholder, AdminTvCollectionTouch touch, Action<string> typed, Action more, Action retry)
    {
        (_placeholder, _typed) = (placeholder, typed);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(_value);
        var arrows = Kit.Icon("chevrons-up-down", 16);
        arrows.Opacity = .5;
        Grid.SetColumn(arrows, 1);
        row.Children.Add(arrows);
        Box = touch.Add(Kit.Action("", id, height: 36));
        Box.Content = row;
        Box.Width = 224;
        Box.Padding = new(12, 0, 12, 0);
        Box.FontWeight = FontWeights.Normal;
        Box.HorizontalAlignment = HorizontalAlignment.Left;
        Box.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Box.Background = Ui.Brush("AppBackgroundBrush");
        Box.BorderBrush = Ui.Brush("InputBorderBrush");
        AutomationProperties.SetName(Box, label);
        Root = TvUi.Field(label, Box, 12);

        _search = touch.Add(LogsNativeUi.Input(Text.T("access.picker.search"), id + "Search", double.NaN));
        _search.BorderBrush = Ui.Brush("InputBorderBrush");
        AutomationProperties.SetName(_search, Text.T("access.picker.searchLabel", ("label", label)));
        _search.TextChanging += (_, args) => { if (args.IsContentChanging) typed(_search.Text); };
        _options = new(() => new AdminTvCollectionOption(() => _flyout!.Hide()));
        _scroll = Kit.Named(TvUi.ListScroll(_options.Root, 288), id + "List", label);
        _state.TextAlignment = TextAlignment.Center;
        _state.Margin = new(8, 12, 8, 12);
        _failed = new(id + "Failed", touch, retry, Text.T("access.picker.loadFailed"), "common.tryAgain");
        _failed.Root.Margin = new(8);
        _more = touch.Add(Kit.Action("", id + "More", style: "GhostButtonStyle"));
        _more.HorizontalAlignment = HorizontalAlignment.Stretch;
        _more.Click += (_, _) => more();
        var content = new StackPanel { Width = 334, Spacing = 8, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled, Children = { _search, _scroll, _state, _failed.Root, _moreFailed, _more } };
        _flyout = Kit.Popover(content, 8, 352);
        _flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
        // The next time it opens on all of them again.
        _flyout.Closed += (_, _) => { if (_search.Text.Length > 0) { _search.Text = ""; _typed(""); } };
        _flyout.Opened += (_, _) => _search.Focus(FocusState.Programmatic);
        Box.Click += (_, _) => _flyout.ShowAt(Box);
    }

    /// <param name="options">The choices with their ids, or null before they are read.</param>
    internal void Show(string? value, string? chosen, IReadOnlyList<(string Id, string Label, Func<bool> Pick)>? options, bool loading, bool failed, bool hasMore, bool readingMore, bool moreFailed, bool enabled)
    {
        Kit.SetText(_value, value ?? _placeholder);
        Kit.SetTip(_value, value);
        _value.Foreground = value == null ? Kit.Muted : Kit.Ink;
        AutomationProperties.SetItemStatus(Box, _value.Text);
        Box.IsEnabled = enabled;
        _failed.Show(failed);
        var none = !loading && !failed && options is { Count: 0 };
        TvUi.Say(_state, failed ? null : options == null ? Text.T("access.picker.loading") : none ? Text.T("access.picker.none") : null);
        Kit.Show(_scroll, !failed && options is { Count: > 0 });
        if (options != null) _options.Show([.. options.Select(option => option.Id)], (view, at) => view.Show(options[at].Pick, options[at].Label, options[at].Id == chosen));
        TvUi.Say(_moreFailed, moreFailed ? Text.T("access.picker.moreFailed") : null);
        Kit.Show(_more, hasMore || moreFailed);
        Kit.Relabel(_more, Text.T(moreFailed ? "common.tryAgain" : "access.picker.more"));
        _more.IsEnabled = !readingMore;
    }
}

/// <summary>One choice of a picker: a tick on the one picked, and its name.</summary>
internal sealed class AdminTvCollectionOption : Button
{
    private readonly TextBlock _label = TvUi.FromContent(Kit.Text(""));
    private readonly Viewbox _tick = Kit.Icon("check", 16);
    private Func<bool>? _pick;

    internal AdminTvCollectionOption(Action close)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(_tick);
        Grid.SetColumn(_label, 1);
        row.Children.Add(_label);
        Content = row;
        TvUi.AsRow(this, new(8, 6, 8, 6), Kit.RadiusLg);
        Click += (_, _) => { if (_pick?.Invoke() == true) close(); };
    }

    internal void Show(Func<bool> pick, string label, bool chosen)
    {
        _pick = pick;
        Kit.SetText(_label, label);
        _tick.Opacity = chosen ? 1 : 0;
        AutomationProperties.SetName(this, label);
        AutomationProperties.SetAutomationId(this, "TvCollectionsOption_" + label);
        AutomationProperties.SetItemStatus(this, chosen ? "selected" : "");
    }
}
