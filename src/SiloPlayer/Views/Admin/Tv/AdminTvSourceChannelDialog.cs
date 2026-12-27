using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Services.Admin;
using Sheet = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsDialog;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// One live channel (WebUI <c>ChannelEditDialog.tsx</c>): its name and number, where its guide comes from, and what its programs are. The dialog
/// keeps the size it opened with: what comes into it later scrolls in it.
/// </summary>
internal sealed class AdminTvSourceChannelDialog
{
    /// <summary>The dialog's own parts around its fields: its edges, title, sentence and buttons.</summary>
    private const double Around = 236;
    /// <summary>How high the fields are at most, and are from the start where guide channels are suggested.</summary>
    private const double MostHigh = 620;
    private const double ResultsHigh = 256;

    private readonly AdminTvSourceChannelEditor _editor;
    private readonly Page _page;
    private readonly AdminTvSourceChannelInput _name, _number, _search;
    private readonly TextBlock _nameProblem = Parts.Problem("TvSourceChannelNameError"), _numberProblem = Parts.Problem("TvSourceChannelNumberError"),
        _kindProblem = Parts.Problem("TvSourceChannelKindError"), _error = Parts.Problem("TvSourceChannelError"), _searchProblem = Parts.Problem("TvSourceChannelSearchError");
    private readonly Button _useSource;
    private readonly TextBlock _description = Kit.Text("", muted: true), _sourceNumber = Kit.Text("", 12, muted: true, wrap: false);
    private readonly StackPanel _sourceLine = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly TextBlock _now = Kit.Text("", 12, muted: true, wrap: false), _nowKey = Parts.Key(), _nowReason = Kit.Text("", 12, muted: true);
    private readonly StackPanel _suggested = new() { Spacing = 8 };
    private readonly Border _suggestedBox;
    private readonly TextBlock _suggestedWait = Kit.Polite(Kit.Text(Text.T("common.loading"), muted: true));
    private readonly Border _suggestedFrame;
    private readonly AdminTvGuideOfferList _suggestedList, _foundList;
    private readonly (AdminTvGuideWay Way, RadioButton Button, TextBlock Help)[] _ways;
    private readonly Border _picking;
    private readonly TextBlock _noneSuggested = Kit.Text(Text.T("live.suggest.none"), muted: true);
    private readonly AdminTvSelect _source, _kind, _placeholder;
    private readonly AdminTvSourceChannelFacts _picked = new();
    private readonly TextBlock _pickedKey = Parts.Key(muted: false);
    private readonly StackPanel _results = new() { Spacing = 8 };
    private readonly TextBlock _foundState = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvSourceChannelFoundState"));
    private readonly ScrollViewer _foundScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Button _more;
    private readonly ContentControl _fields = new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Grid _frame = new();
    private readonly Border _changed;
    private readonly TextBlock _changedFields = Kit.Text("", muted: true);
    private readonly TextBlock _gone = Parts.Problem("TvSourceChannelGone");
    private readonly Button _cancel, _save;
    private readonly ContentDialog _dialog;
    private bool _queued, _left;

    internal static AdminTvSourceChannelsDialog Create(Page page, AdminTvSourceChannelEditor editor, Action close)
    {
        var view = new AdminTvSourceChannelDialog(page, editor, close);
        return new()
        {
            Dialog = view._dialog, Follow = view.Follow, Leave = view.Leave,
            Refuse = () =>
            {
                if (editor.IsSaving) return false;
                close();
                return true;
            },
        };
    }

    private AdminTvSourceChannelDialog(Page page, AdminTvSourceChannelEditor editor, Action close)
    {
        (_page, _editor) = (page, editor);
        var window = Sheet.WindowOf(page);
        var narrow = window.Width < 640;

        // --- Name and number
        _name = new(Text.T("live.field.name"), "TvSourceChannelNameInput", AdminTvSourceChannelEditor.MaxNameLength, editor.SetName);
        _number = new(Text.T("live.channel.number"), "TvSourceChannelNumberInput", AdminTvSourceChannelEditor.MaxNumberLength, editor.SetNumber);
        _number.Box.InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } };
        foreach (var input in new[] { _name, _number }) Sheet.SendOnEnter(input, editor.SaveAsync);
        var identity = Columns(narrow, new(1, GridUnitType.Star), new(128), 16,
            Parts.Field(Text.T("live.field.name"), _name.Box, _nameProblem), Parts.Field(Text.T("live.channel.number"), _number.Box, _numberProblem));
        var first = new StackPanel { Spacing = 8, Children = { identity } };
        if (editor.ListOrderHint is { } hint) first.Children.Add(Kit.Text(hint, 12, muted: true));
        _useSource = Kit.Action(Text.T("live.channel.useSourceNumber"), "TvSourceChannelUseSourceNumber", style: "GhostButtonStyle", height: 24);
        _useSource.FontSize = 12;
        _useSource.Padding = new(8, 0, 8, 0);
        _useSource.Click += (_, _) => editor.UseSourceNumber();
        _sourceLine.Children.Add(_sourceNumber);
        _sourceLine.Children.Add(_useSource);
        first.Children.Add(_sourceLine);

        // --- The guide: as it is, what is suggested, and the ways to find one
        _suggestedList = new(0, () => new AdminTvGuideChoiceView("TvSourceChannelSuggested", Pick), (view, offer, at) => ((AdminTvGuideChoiceView)view).Show(offer, editor.IsPicked(offer), at > 0));
        _suggestedFrame = Frame(_suggestedList.Root);
        foreach (var part in new FrameworkElement[] { Kit.Text(Text.T("live.suggest.heading"), medium: true), _suggestedWait, _suggestedFrame }) _suggested.Children.Add(part);
        _suggestedBox = Box(_suggested);
        _ways =
        [
            Way(AdminTvGuideWay.Auto, "live.mapping.auto", "live.mapping.autoHelp"),
            Way(AdminTvGuideWay.Pick, "live.mapping.pick", "live.mapping.pickHelp"),
            Way(AdminTvGuideWay.Off, "live.mapping.off", "live.mapping.offHelp"),
        ];
        var legend = Kit.Text(Text.T("live.mapping.legend"), medium: true);
        AutomationProperties.SetHeadingLevel(legend, AutomationHeadingLevel.Level3);
        var guide = new StackPanel
        {
            Spacing = 8, Children = { legend, new AdminTvSourceChannelFacts { Children = { _now, _nowKey } }, _nowReason },
        };
        // Suggested at once for a channel without a guide. For one that has a guide they come with the wish to pick another: under the ways then, so
        // that the one just pressed stays where it is.
        var suggestsFirst = !editor.Channel.HasGuide;
        if (suggestsFirst) guide.Children.Add(_suggestedBox);
        foreach (var way in _ways) guide.Children.Add(way.Button);
        guide.Children.Add(Kit.Text(Text.T("live.mapping.timing"), 12, muted: true));
        if (!suggestsFirst) guide.Children.Add(_suggestedBox);

        // --- A guide channel picked by hand
        _source = new("TvSourceChannelGuideSource", Text.T("live.mapping.source"), double.NaN);
        _source.Box.HorizontalAlignment = HorizontalAlignment.Stretch;
        _source.Chosen += id =>
        {
            // One that is off is only shown as what the stored pick names.
            if (editor.UsableGuides.Any(one => one.Id == id)) editor.SetGuideSource(id);
            else Follow();
        };
        _source.Box.DropDownOpened += (_, _) =>
        {
            var listed = editor.ListedGuides;
            for (var at = 0; at < listed.Count; at++) if (_source.Box.ContainerFromIndex(at) is ComboBoxItem item) item.IsEnabled = listed[at].Enabled;
        };
        _search = new(Text.T("live.mapping.search"), "TvSourceChannelGuideSearch", AdminTvSourceChannelFilter.MaxSearchLength, editor.SetTyped, editor.SearchPlaceholder);
        _picked.Children.Add(Kit.Text(Text.T("live.mapping.chosen"), wrap: false));
        _picked.Children.Add(Kit.Named(_pickedKey, "TvSourceChannelPickedKey"));
        _foundList = new(0, () => new AdminTvGuideChoiceView("TvSourceChannelFound", Pick), (view, offer, at) => ((AdminTvGuideChoiceView)view).Show(offer, editor.IsPicked(offer), at > 0));
        _foundList.Replaced += () => _foundScroll.ChangeView(null, 0, null, disableAnimation: true);
        _foundScroll.Content = _foundList.Root;
        _foundState.Margin = new(12, 8, 12, 8);
        _foundState.VerticalAlignment = VerticalAlignment.Top;
        var found = Frame(new Grid { Children = { _foundScroll, _foundState } });
        // As high as the longest list from the first letter: what is under it stays while the search changes what it finds.
        found.Height = ResultsHigh;
        _more = Kit.Action(Text.T("live.mapping.more"), "TvSourceChannelFoundMore", style: "GhostButtonStyle");
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.Click += (_, _) => _ = editor.Search.MoreAsync();
        foreach (var part in new FrameworkElement[] { found, _searchProblem, _more }) _results.Children.Add(part);
        _picking = Box(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                _noneSuggested,
                Columns(narrow, new(1, GridUnitType.Star), new(1, GridUnitType.Star), 12, Parts.Field(Text.T("live.mapping.source"), _source.Box), Parts.Field(Text.T("live.mapping.search"), _search.Box)),
                _picked, _results,
            },
        });

        // --- What its programs are, and what stands where the guide has none
        _kind = new("TvSourceChannelKind", Text.T("channels.field.programKind"), 224);
        _kind.Chosen += editor.SetKind;
        _placeholder = new("TvSourceChannelPlaceholder", Text.T("live.mapping.placeholder.label"), 224);
        _placeholder.Chosen += value => editor.SetPlaceholder(long.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        foreach (var select in new[] { _kind, _placeholder }) select.Box.HorizontalAlignment = HorizontalAlignment.Left;

        var fields = new StackPanel
        {
            Spacing = 20, Padding = new(0, 0, 14, 0),
            Children =
            {
                first, guide, _picking,
                Parts.Field(Text.T("channels.field.programKind"), _kind.Box, Kit.Text(Text.T("channels.field.programKindHelp"), 12, muted: true), _kindProblem),
                Parts.Field(Text.T("live.mapping.placeholder.label"), _placeholder.Box, Kit.Text(Text.T("live.mapping.placeholder.help"), 12, muted: true)),
            },
        };
        _fields.Content = fields;
        _scroll.Content = _fields;
        // The bar has its room beside the fields.
        _scroll.Margin = new(0, 0, -14, 0);

        _gone.Text = Text.T("live.channel.gone");
        _changed = Kit.Polite(Kit.Subtle(new StackPanel { Spacing = 4, Children = { Kit.Text(Text.T("live.channel.changed")), _changedFields } }));
        Kit.Named(_changed, "TvSourceChannelChanged");
        _frame.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _frame.Children.Add(_scroll);
        // What is said of the whole takes its room from the fields, not from the window.
        foreach (var part in new FrameworkElement[] { _gone, _changed, _error }) part.Margin = new(0, 12, 0, 0);
        var said = new StackPanel { Children = { _gone, _changed, _error } };
        Grid.SetRow(said, 1);
        _frame.Children.Add(said);
        var most = Math.Clamp(window.Height - 32 - Around, 160, MostHigh);
        _frame.MaxHeight = most;
        if (editor.OffersSuggestions) _frame.Height = most;
        // It keeps the height it has once its fields are measured.
        else fields.SizeChanged += (_, _) => { if (double.IsNaN(_frame.Height) && _frame.ActualHeight > 0) _frame.Height = _frame.ActualHeight; };

        _cancel = Sheet.Cancel("TvSourceChannelCancel", close);
        _save = Sheet.Submit(Text.T("common.save"), "TvSourceChannelSave", editor.SaveAsync);
        _save.MinWidth = 88;
        var content = new StackPanel { Spacing = 16, Children = { _description, _frame, Sheet.Footer(null, _cancel, _save) } };
        _dialog = Sheet.New(page, editor.Title, content, 576, "TvSourceChannelDialog");
        _dialog.Opened += (_, _) => _name.Box.Focus(FocusState.Programmatic);
        editor.Changed += QueueFollow;
        editor.FocusAsked += Aim;

        (AdminTvGuideWay, RadioButton, TextBlock) Way(AdminTvGuideWay way, string label, string help)
        {
            var (button, under) = Parts.Choice(Text.T(label), Text.T(help), "TvSourceChannelWay", "TvSourceChannelWay" + way, () => editor.SetWay(way));
            return (way, button, under);
        }
    }

    private void Pick(AdminTvGuideOffer offer) => _editor.Pick(offer);

    private void Aim(AdminTvSourceChannelField field)
    {
        var input = (field == AdminTvSourceChannelField.Name ? _name : _number).Box;
        input.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        input.Focus(FocusState.Programmatic);
    }

    private void Leave()
    {
        _left = true;
        _editor.Changed -= QueueFollow;
        _editor.FocusAsked -= Aim;
    }

    private void QueueFollow()
    {
        if (_queued || _left) return;
        _queued = _page.DispatcherQueue.TryEnqueue(() =>
        {
            _queued = false;
            try { if (!_left) Follow(); }
            // A dispatcher callback must not throw into WinUI's message loop.
            catch (Exception error) { Core.Services.LocalLog.AppendException("admin_monitor.txt", error, "tv source channel dialog draw"); }
        });
    }

    private void Follow()
    {
        var channel = _editor.Channel;
        if (!Equals(_dialog.Title, _editor.Title)) _dialog.Title = _editor.Title;
        _name.Show(_editor.Name);
        _number.Show(_editor.Number);
        Parts.Say(_nameProblem, _editor.NameError);
        Parts.Say(_numberProblem, _editor.NumberError);
        Kit.SetText(_description, _editor.Description);
        Parts.Show(_sourceLine, _editor.SourceNumber != null);
        Kit.SetText(_sourceNumber, _editor.SourceNumber is { } own ? Text.T("live.channel.sourceNumber", ("number", own)) : "");
        var offers = _editor.OfferedNumber != null;
        _useSource.Opacity = offers ? 1 : 0;
        _useSource.IsEnabled = _useSource.IsHitTestVisible = _useSource.IsTabStop = offers;
        AutomationProperties.SetAccessibilityView(_useSource, offers ? AccessibilityView.Content : AccessibilityView.Raw);

        Kit.SetText(_now, Text.T("live.mapping.now", ("how", Presentation.MatchText(channel.Guide.Match))));
        Kit.SetText(_nowKey, channel.Guide.ChannelKey ?? "");
        var reason = Presentation.MatchReason(channel.Guide.Match);
        Parts.Show(_nowReason, reason != null);
        Kit.SetText(_nowReason, reason ?? "");

        var suggested = _editor.Suggested;
        var waits = suggested.IsPending;
        Parts.Show(_suggestedBox, _editor.OffersSuggestions && (waits || suggested.Offers.Count > 0));
        Parts.Show(_suggestedWait, waits);
        Parts.Show(_suggestedFrame, !waits);
        _suggestedList.Set(suggested.Offers);

        foreach (var (way, button, help) in _ways)
        {
            button.IsChecked = _editor.Guide.Way == way;
            if (way != AdminTvGuideWay.Pick) continue;
            button.IsEnabled = _editor.CanPick;
            Kit.SetText(help, Text.T(_editor.CanPick ? "live.mapping.pickHelp" : "live.mapping.noGuideSources"));
            AutomationProperties.SetHelpText(button, help.Text);
        }

        var picks = _editor.Guide.Way == AdminTvGuideWay.Pick;
        Parts.Show(_picking, picks);
        if (picks) FollowPicking(waits);

        _kind.Set([.. Presentation.ProgramKinds.Select(kind => (kind, Presentation.KindText(kind)))], _editor.Kind);
        Parts.Say(_kindProblem, _editor.KindError);
        var seconds = _editor.Guide.PlaceholderSeconds;
        _placeholder.Set([.. Presentation.PlaceholderChoices(seconds).Select(choice => (Invariant(choice), Presentation.PlaceholderText(choice)))], Invariant(seconds));

        Parts.Show(_gone, _editor.IsGone);
        Parts.Show(_changed, !_editor.IsGone && _editor.ChangedElsewhere != null);
        Parts.Show(_changedFields, _editor.ChangedFieldsText != null);
        Kit.SetText(_changedFields, _editor.ChangedFieldsText ?? "");
        Parts.Say(_error, _editor.Error);

        _fields.IsEnabled = _cancel.IsEnabled = !_editor.IsSaving;
        _save.IsEnabled = _editor.CanSave;
        Kit.Relabel(_save, Text.T(_editor.IsSaving ? "web.ui.saving" : "common.save"));

        static string Invariant(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void FollowPicking(bool waits)
    {
        Parts.Show(_noneSuggested, !waits && !_editor.Suggested.Failed && _editor.Suggested.Offers.Count == 0);
        _source.Set([.. _editor.ListedGuides.Select(guide => (guide.Id, guide.Name))], _editor.Guide.GuideSourceId);
        _search.Box.IsEnabled = _editor.CanSearch;
        _search.Show(_editor.Typed);
        Parts.Show(_picked, _editor.Guide.Key.Length > 0);
        Kit.SetText(_pickedKey, _editor.Guide.Key);
        var search = _editor.Search;
        Parts.Show(_results, _editor.HasSearch);
        _foundList.Set(search.Failed ? [] : search.Offers);
        // What was found before stays until the next answer is in, and cannot be mistaken for it.
        _foundScroll.IsEnabled = !search.IsPending;
        _foundScroll.Opacity = search.IsPending ? .6 : 1;
        Parts.Show(_foundState, !search.Failed && search.Offers.Count == 0);
        Kit.SetText(_foundState, Text.T(search.IsPending ? "common.loading" : "live.mapping.noneFound"));
        Parts.Say(_searchProblem, search.Failed || search is { Partial: true, IsPending: false } ? Text.T("live.mapping.searchFailed") : null);
        Parts.Show(_more, search.HasMore);
        _more.IsEnabled = !search.IsReadingMore;
    }

    /// <summary>Two parts beside each other, or under each other in a narrow window.</summary>
    private static Grid Columns(bool narrow, GridLength first, GridLength second, double gap, FrameworkElement one, FrameworkElement other)
    {
        var grid = new Grid { ColumnSpacing = gap, RowSpacing = gap };
        if (narrow)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(other, 1);
        }
        else
        {
            grid.ColumnDefinitions.Add(new() { Width = first });
            grid.ColumnDefinitions.Add(new() { Width = second });
            Grid.SetColumn(other, 1);
        }
        grid.Children.Add(one);
        grid.Children.Add(other);
        return grid;
    }

    private static Border Box(FrameworkElement content) => new()
    {
        Child = content, Padding = new(12), CornerRadius = new(Kit.RadiusXl), BorderThickness = new(1), BorderBrush = Ui.Solid(Ui.Border, .7),
    };

    private static Border Frame(FrameworkElement content) => new() { Child = content, CornerRadius = new(Kit.RadiusMd), BorderThickness = new(1), BorderBrush = Kit.Line };
}

/// <summary>One guide channel of the editor, as a choice: its name, its key, and why it is suggested.</summary>
internal sealed class AdminTvGuideChoiceView : ContentControl
{
    private readonly RadioButton _button;
    private readonly Border _line = new() { BorderBrush = Kit.Line };
    private readonly TextBlock _name = Parts.Name();
    private readonly TextBlock _key = Parts.Key();
    private readonly TextBlock _why = Kit.Text("", 12, muted: true, wrap: false);
    private readonly string _id;
    private AdminTvGuideOffer? _offer;

    /// <param name="id">What the choices of one list are called: only one of them can be chosen.</param>
    internal AdminTvGuideChoiceView(string id, Action<AdminTvGuideOffer> pick)
    {
        _id = id;
        IsTabStop = false;
        HorizontalAlignment = HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _button = new()
        {
            Content = new StackPanel { Children = { _name, new AdminTvSourceChannelFacts { Children = { _key, _why } } } }, GroupName = id, MinWidth = 0, MinHeight = 40, Padding = new(8, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new(12, 2, 12, 2),
        };
        _button.Click += (_, _) => { if (_offer is { } offer) pick(offer); };
        _line.Child = _button;
        _line.Background = Kit.Clear;
        _line.PointerEntered += (_, _) => _line.Background = Ui.Brush("AccentBackgroundBrush");
        _line.PointerExited += (_, _) => _line.Background = Kit.Clear;
        Content = _line;
    }

    internal void Show(AdminTvGuideOffer offer, bool chosen, bool divided)
    {
        _offer = offer;
        Kit.SetText(_name, offer.Label);
        Kit.SetTip(_name, offer.Label);
        Kit.SetText(_key, offer.Key);
        var why = Presentation.ReasonText(offer.Reason) ?? "";
        Kit.SetText(_why, why);
        Parts.Show(_why, why.Length > 0);
        _line.BorderThickness = new(0, divided ? 1 : 0, 0, 0);
        _button.IsChecked = chosen;
        AutomationProperties.SetAutomationId(_button, _id + "_" + offer.GuideSourceId + "_" + offer.Key);
        AutomationProperties.SetName(_button, string.Join(", ", new[] { offer.Label, offer.Key, why }.Where(part => part.Length > 0)));
    }
}
