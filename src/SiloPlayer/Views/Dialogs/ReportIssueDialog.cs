using System.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views.Dialogs;

/// <summary>
/// "Report an issue" (WebUI <c>components/issues/ReportProblemDialog.tsx</c> at bc17dc056): sm:max-w-md, the title with the
/// subject and who sees the report, "What's wrong?" pills in the server's order, the version picker for a movie or episode
/// with two or more versions, the details with the 2000-character limit, the refusal in red, and Cancel / Report issue.
/// After a report it thanks the viewer, with View issue and Done. Its own content scrolls; the commands stay below it.
/// One instance per opening, so each opening is a new report. The playback form (W06) is the same dialog with
/// <see cref="ReportIssueViewModel.Playback"/> set.
/// </summary>
public sealed class ReportIssueDialog : ContentDialog
{
    private const double MaxDialogWidth = 448;
    private static readonly Thickness DialogPadding = new(24);
    private readonly ReportIssueViewModel _model;
    private readonly AccessibilityService? _accessibility;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private CancellationTokenRegistration _ownerRegistration;
    private readonly Button _cornerClose;
    private bool _closed;
    private readonly Grid _header = new();
    private readonly StackPanel _titleRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly ContentPresenter _titleIcon = new() { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = Text("", 18, weight: FontWeights.SemiBold);
    private readonly ScrollViewer _scroll;
    // Shown over the body's last 24px while there is more below: the cut line fades, so it reads as scrollable rather than clipped.
    private readonly Border _more = new() { Height = 24, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    // The same at the top while the body is scrolled down, so a line cut by the top edge reads as scrolled past too.
    private readonly Border _less = new() { Height = 24, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private const double ScrollGutter = 16;
    // DialogContent's gap-4: the body ends 16px above the commands.
    private const double CommandsGap = 16;
    private readonly StackPanel _form = new() { Spacing = 16 };
    private readonly StackPanel _sent = new() { Spacing = 8 };
    private readonly TextBlock _subject = Text("", 14, weight: FontWeights.Medium);
    private readonly TextBlock _description = Text("", 14, muted: true);
    private readonly TextBlock _categoryLabel = Text("", 14, weight: FontWeights.Medium);
    private readonly WrapPanel _categories = new() { HorizontalSpacing = 8, VerticalSpacing = 8 };
    private readonly StackPanel _versionPanel = new() { Spacing = 8 };
    private readonly TextBlock _versionLabel = Text("", 14, weight: FontWeights.Medium);
    private readonly ComboBox _version = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
    private readonly TextBlock _noteLabel = Text("", 14, weight: FontWeights.Medium);
    private readonly TextBox _note;
    private readonly TextBlock _noteTooLong = Text("", 12, brush: "ErrorBrush");
    private readonly TextBlock _noteHint = Text("", 12, muted: true);
    private readonly TextBlock _playback = Text("", 12, muted: true);
    private readonly TextBlock _error = Text("", 14, brush: "ErrorBrush");
    private readonly WrapPanel _statusError = new() { HorizontalSpacing = 8, VerticalSpacing = 8 };
    private readonly TextBlock _statusErrorText = Text("", 14, brush: "ErrorBrush");
    private readonly Button _statusRetry;
    private readonly TextBlock _statusRetryText = Text("", 13, weight: FontWeights.Medium, wrap: false);
    private readonly TextBlock _sentDescription = Text("", 14, muted: true);
    private bool _syncing;
    private bool _scaledForm, _scaledSent;

    /// <summary>The report the viewer chose to open with View issue, once the dialog has closed.</summary>
    public string? ViewReportId { get; private set; }

    public ReportIssueViewModel Model => _model;

    public ReportIssueDialog(ReportIssueViewModel model, AccessibilityService? accessibility, CancellationToken ownerLifetime = default)
    {
        _model = model;
        _accessibility = accessibility;
        _token = _lifetime.Token;
        EditorDialogPresentation.Configure(this, MaxDialogWidth, DialogPadding);
        _cornerClose = EditorDialogPresentation.CornerClose(this);
        // DialogHeader gap-2: the title, the subject and the description sit 8px apart; the form's sections 16px (grid gap-4).
        Resources["ContentDialogTitleMargin"] = new Thickness(0, 0, 0, 8);

        _titleRow.Children.Add(_titleIcon);
        _titleRow.Children.Add(_title);
        _header.Children.Add(_titleRow);
        Title = _header;

        _subject.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AutomationProperties.SetLiveSetting(_description, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var heading = new StackPanel { Spacing = 8, Children = { _subject, _description } };
        _form.Children.Add(heading);

        // <fieldset> with its legend: a group named "What's wrong?" of pressed / not pressed pills.
        var categoryGroup = new StackPanel { Spacing = 8, Children = { _categoryLabel, _categories } };
        _form.Children.Add(categoryGroup);

        _versionPanel.Children.Add(_versionLabel);
        _versionPanel.Children.Add(_version);
        AutomationProperties.SetLabeledBy(_version, _versionLabel);
        _form.Children.Add(_versionPanel);

        _note = new TextBox
        {
            Style = (Style)Application.Current.Resources["DarkTextBoxStyle"], AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 96, Padding = new Thickness(12, 8, 12, 8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        AutomationProperties.SetLabeledBy(_note, _noteLabel);
        _form.Children.Add(new StackPanel { Spacing = 8, Children = { _noteLabel, _note, _noteTooLong, _noteHint } });
        _form.Children.Add(_playback);
        AutomationProperties.SetLiveSetting(_error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        _form.Children.Add(_error);

        _statusRetry = new Button
        {
            Content = _statusRetryText, Style = (Style)Application.Current.Resources["OutlineButtonStyle"], MinHeight = 32, Height = 32, Padding = new Thickness(12, 0, 12, 0),
        };
        _statusRetry.Click += async (_, _) => await _model.OpenAsync(_token);
        AutomationProperties.SetLiveSetting(_statusErrorText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        _statusError.Children.Add(_statusErrorText);
        _statusError.Children.Add(_statusRetry);
        _form.Children.Add(_statusError);

        _sent.Children.Add(_sentDescription);

        _scroll = new ScrollViewer
        {
            Content = _form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        // The body is the scroller with the fade over its foot. A 16px lane on the right opens only while the body scrolls, so an
        // expanded scrollbar never sits on the fields and a body that fits keeps its full width.
        var background = Application.Current.Resources["AppBackgroundBrush"] is SolidColorBrush surface ? surface.Color : Microsoft.UI.Colors.Black;
        var transparent = background; transparent.A = 0;
        _more.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1),
            GradientStops = { new GradientStop { Color = transparent, Offset = 0 }, new GradientStop { Color = background, Offset = 1 } },
        };
        _less.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1),
            GradientStops = { new GradientStop { Color = background, Offset = 0 }, new GradientStop { Color = transparent, Offset = 1 } },
        };
        Content = new Grid { Children = { _scroll, _more, _less } };
        _scroll.SizeChanged += (_, _) => UpdateScrollState();
        _scroll.ViewChanged += (_, _) => UpdateScrollState();
        _form.SizeChanged += (_, _) => UpdateScrollState();
        _sent.SizeChanged += (_, _) => UpdateScrollState();
        DefaultButton = ContentDialogButton.Primary;

        BuildCategories();
        BuildVersions();
        _note.TextChanged += (_, _) => { if (!_syncing) _model.Description = _note.Text; };
        _version.SelectionChanged += (_, _) =>
        {
            if (_syncing || _version.SelectedIndex < 0) return;
            _model.FileId = _version.SelectedIndex == 0 ? ReportIssueViewModel.AllVersions : ReportIssueViewModel.VersionId(_model.Versions[_version.SelectedIndex - 1]);
        };
        _model.PropertyChanged += Model_PropertyChanged;

        _scroll.Loaded += (_, _) => { EditorDialogPresentation.PlaceCornerClose(this, _header, _cornerClose); Reflow(); };
        Opened += async (_, _) =>
        {
            _ownerRegistration = ownerLifetime.Register(() => { _lifetime.Cancel(); CloseRetiredDialog(); });
            _model.StatusStore.Changed += StatusChanged;
            if (_token.IsCancellationRequested || !_model.IsCurrentOwner) { CloseRetiredDialog(); return; }
            EditorDialogPresentation.PlaceCornerClose(this, _header, _cornerClose);
            if (XamlRoot != null) XamlRoot.Changed += RootChanged;
            Reflow();
            ScaleOnce(ref _scaledForm, _form, _titleRow);
            await _model.OpenAsync(_token);
        };
        PrimaryButtonClick += async (_, args) =>
        {
            if (_token.IsCancellationRequested || !_model.IsCurrentOwner)
            {
                args.Cancel = true;
                CloseRetiredDialog();
                return;
            }
            if (_model.Created is { } created)
            {
                // "View issue": the page opens it once the dialog has closed.
                ViewReportId = created.Id;
                return;
            }
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try { await _model.SubmitAsync(_token); }
            finally
            {
                deferral.Complete();
                if (_token.IsCancellationRequested || !_model.IsCurrentOwner) CloseRetiredDialog();
            }
        };
        Closing += (_, args) => { if (_model.IsSending) args.Cancel = true; };
        Closed += (_, _) =>
        {
            _closed = true;
            _ownerRegistration.Dispose();
            _lifetime.Cancel();
            _lifetime.Dispose();
            _model.StatusStore.Changed -= StatusChanged;
            _model.PropertyChanged -= Model_PropertyChanged;
            if (XamlRoot != null) XamlRoot.Changed -= RootChanged;
        };
        AppLocalization.Register(this, () => { BuildCategories(); BuildVersions(); Render(); });
        Render();
    }

    private void StatusChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed) return;
        if (_token.IsCancellationRequested || !_model.IsCurrentOwner) CloseRetiredDialog();
        else _model.FollowStatus();
    });

    private void CloseRetiredDialog() => DispatcherQueue.TryEnqueue(() =>
    {
        // If a send owns a button deferral, it will close after cancellation settles and releases it.
        if (!_closed && !_model.IsSending) Hide();
    });

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReportIssueViewModel.IsSending))
        {
            _cornerClose.IsEnabled = !_model.IsSending;
            if (FindCommands() is { } commands) commands.Close.IsEnabled = !_model.IsSending;
        }
        if (e.PropertyName == nameof(ReportIssueViewModel.Categories)) BuildCategories();
        if (e.PropertyName == nameof(ReportIssueViewModel.Created) && _model.Created != null) ShowSent();
        Render();
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Reflow();

    private bool Narrow => (XamlRoot?.Size.Width ?? 1024) < 640;

    /// <summary>DialogFooter: Cancel and Report issue at the end, stacked (Report issue first) below the sm breakpoint.</summary>
    private void Reflow()
    {
        var narrow = Narrow;
        var maxWidth = Math.Min(MaxDialogWidth, Math.Max(0, (XamlRoot?.Size.Width ?? 1024) - 32));
        Resources["ContentDialogMaxWidth"] = maxWidth;
        // The template reads that resource once, when it applies; set the surface itself so the 16px window margin holds
        // however the template and this pass are ordered (w06-e: 440px wide in a 460px window).
        if (Descendants(this).OfType<Border>().FirstOrDefault(border => border.Name == "BackgroundElement") is { } surface) surface.MaxWidth = maxWidth;
        EditorDialogPresentation.ReflowCommands(this, narrow, DialogPadding, buttonHeight: 36, stackNarrow: true);
        var commands = FindCommands();
        if (commands is { } available) available.Close.IsEnabled = !_model.IsSending;
        // The template pads the body 24px below and the commands 24px above: 48px where the WebUI has gap-4. The body runs down to
        // the commands' 16px top padding instead, so all the dialog's height between the header and the commands is the body's
        // and the scroll area ends on that padding boundary.
        if (Descendants(this).OfType<ContentPresenter>().FirstOrDefault(presenter => presenter.Name == "Content") is { } presenter &&
            VisualTreeHelper.GetParent(presenter) is Grid area)
            area.Padding = new Thickness(DialogPadding.Left, DialogPadding.Top, DialogPadding.Right, 0);
        if (commands is { } spaced) spaced.Grid.Padding = new Thickness(DialogPadding.Left, CommandsGap, DialogPadding.Right, DialogPadding.Bottom);
        if (commands is { } found && _model.Created != null)
        {
            // Sent: View issue (outline) then Done (primary), as the WebUI footer; stacked with Done first.
            var (grid, primary, close) = found;
            primary.Style = (Style)Application.Current.Resources["OutlineButtonStyle"];
            primary.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            primary.Foreground = IssueUi.Resource("PrimaryTextBrush");
            close.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            close.Background = IssueUi.Resource("AccentBrush");
            close.Foreground = IssueUi.Resource("AccentForegroundBrush");
            close.BorderThickness = new Thickness(0);
            foreach (var button in new[] { primary, close }) { button.MinHeight = 36; button.Height = 36; button.FontSize = 14; button.Padding = new Thickness(16, 4, 16, 4); button.CornerRadius = new CornerRadius(8); }
            if (narrow) { Grid.SetRow(close, 0); Grid.SetRow(primary, 2); }
            else { Grid.SetColumn(primary, 1); Grid.SetColumn(close, 3); }
            _ = grid;
        }
        if (commands is { } scaled) _accessibility?.ApplySaved(scaled.Grid);
    }

    /// <summary>
    /// The scroll lane and the fade follow whether the body scrolls. Stable: a lane only narrows the text (it can only grow
    /// taller and keep scrolling), and dropping it only widens the text (it can only get shorter and keep fitting).
    /// </summary>
    private void UpdateScrollState()
    {
        if (_scroll.Content is not FrameworkElement content) return;
        var scrolls = _scroll.ScrollableHeight > 0.5;
        var lane = scrolls ? ScrollGutter : 0;
        if (content.Margin.Right != lane) content.Margin = new Thickness(0, 0, lane, 0);
        if (_more.Margin.Right != lane) _more.Margin = new Thickness(0, 0, lane, 0);
        if (_less.Margin.Right != lane) _less.Margin = new Thickness(0, 0, lane, 0);
        var more = scrolls && _scroll.VerticalOffset < _scroll.ScrollableHeight - 0.5 ? Visibility.Visible : Visibility.Collapsed;
        if (_more.Visibility != more) _more.Visibility = more;
        var less = scrolls && _scroll.VerticalOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        if (_less.Visibility != less) _less.Visibility = less;
    }

    private (Grid Grid, Button Primary, Button Close)? FindCommands()
    {
        var grid = Descendants(this).OfType<Grid>().FirstOrDefault(candidate => candidate.Name == "CommandSpace");
        if (grid == null) return null;
        var primary = grid.Children.OfType<Button>().FirstOrDefault(button => button.Name == "PrimaryButton");
        var close = grid.Children.OfType<Button>().FirstOrDefault(button => button.Name == "CloseButton");
        return primary == null || close == null ? null : (grid, primary, close);
    }

    private void BuildCategories()
    {
        _categories.Children.Clear();
        foreach (var category in _model.Categories)
        {
            var label = Text(IssueText.CategoryLabel(category), 14, weight: FontWeights.Medium, wrap: false);
            // size sm, rounded-full; default (primary) when chosen, else outline; no colour transition.
            var pill = new PillButton
            {
                Content = label, Tag = category, MinHeight = 32, Height = 32, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(16),
            };
            AutomationProperties.SetName(pill, label.Text);
            pill.Click += Pill_Click;
            _categories.Children.Add(pill);
            // Pills rebuilt after the dialog's one scaling pass (the fresh status read) scale their own label: the label is not
            // in the visual tree until the pill's template applies, so a pass over the panel would miss it (w05-b).
            if (_scaledForm) _accessibility?.ApplySaved(label);
        }
        Render();
    }

    private void Pill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not PillButton { Tag: string category }) return;
        _model.Category = category;
        Render();
    }

    private void BuildVersions()
    {
        _syncing = true;
        _version.Items.Clear();
        _version.Items.Add(AppStrings.Get("web.issues.version.all"));
        var versions = _model.Versions;
        var labels = versions.Select(file => IssueText.VersionChoiceLabel(file.EditionRaw, ItemDetailPage.BuildQualitySummary(file),
            file.FileId, file.PresentationPartIndex, file.PresentationPartTotal)).ToArray();
        foreach (var group in Enumerable.Range(0, labels.Length).GroupBy(i => labels[i]).Where(group => group.Count() > 1).ToArray())
            foreach (var i in group)
                if (ItemDetailPage.BuildVersionDetailLine(versions[i]) is { Length: > 0 } detail) labels[i] += " — " + detail;
        foreach (var group in Enumerable.Range(0, labels.Length).GroupBy(i => labels[i]).Where(group => group.Count() > 1).ToArray())
            foreach (var i in group)
                labels[i] += " — " + IssueText.VersionChoiceLabel(null, null, versions[i].FileId, null, null);
        foreach (var label in labels) _version.Items.Add(label);
        var index = _model.FileId == ReportIssueViewModel.AllVersions ? 0 : 1 + versions.ToList().FindIndex(file => ReportIssueViewModel.VersionId(file) == _model.FileId);
        _version.SelectedIndex = Math.Max(0, index);
        _syncing = false;
    }

    private void Render()
    {
        var sending = _model.IsSending;
        _syncing = true;
        if (_model.Created == null)
        {
            _title.Text = AppStrings.Get("web.issues.report.title");
            _subject.Text = _model.SubjectText ?? "";
            _subject.Visibility = _model.SubjectText == null ? Visibility.Collapsed : Visibility.Visible;
            var status = _model.StatusState;
            _description.Text = status == ReportIssueStatusState.Unavailable ? "" : _model.DescriptionKey is { } disclosure
                ? AppStrings.Get(disclosure) : status == ReportIssueStatusState.Loading
                    ? AppStrings.Get("web.item.menu.loading", fallback: "Loading…") : "";
            _description.Visibility = _description.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _categoryLabel.Text = AppStrings.Get("web.issues.report.categoryLabel");
            AutomationProperties.SetName(_categories, _categoryLabel.Text);
            foreach (var pill in _categories.Children.OfType<PillButton>())
            {
                var chosen = (string)pill.Tag == _model.Category;
                if (pill.Pressed != chosen || pill.Style == null)
                {
                    // default (primary) when chosen, else outline; their own hover states keep the text readable.
                    pill.Style = (Style)Application.Current.Resources[chosen ? "AccentButtonStyle" : "OutlineButtonStyle"];
                    pill.CornerRadius = new CornerRadius(16); pill.MinHeight = 32; pill.Height = 32; pill.Padding = new Thickness(12, 0, 12, 0);
                    pill.Pressed = chosen;
                }
                pill.IsEnabled = !sending && status != ReportIssueStatusState.Unavailable;
                ((TextBlock)pill.Content).Foreground = IssueUi.Resource(chosen ? "AccentForegroundBrush" : "PrimaryTextBrush");
            }
            _versionPanel.Visibility = _model.ShowVersionPicker ? Visibility.Visible : Visibility.Collapsed;
            _versionLabel.Text = AppStrings.Get("web.issues.report.versionLabel");
            _version.IsEnabled = !sending;
            _noteLabel.Text = AppStrings.Get(_model.NoteLabelKey);
            _note.PlaceholderText = AppStrings.Get("web.issues.report.notePlaceholder");
            _note.IsEnabled = !sending;
            _note.BorderBrush = IssueUi.Resource(_model.TooLong ? "ErrorBrush" : "InputBorderBrush");
            _noteTooLong.Text = AppStrings.Get("web.issues.report.noteTooLong", new Dictionary<string, object?> { ["max"] = IssuesApi.DescriptionMax });
            _noteTooLong.Visibility = _model.TooLong ? Visibility.Visible : Visibility.Collapsed;
            _noteHint.Text = AppStrings.Get("web.issues.report.noteRequiredHint");
            _noteHint.Visibility = !_model.TooLong && _model.NeedsDescription ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(_note, _noteHint.Visibility == Visibility.Visible ? _noteHint.Text : "");
            _playback.Text = AppStrings.Get("web.issues.report.playbackIncluded");
            _playback.Visibility = _model.Playback != null ? Visibility.Visible : Visibility.Collapsed;
            _error.Text = _model.Error ?? "";
            _error.Visibility = _error.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _statusError.Visibility = status is ReportIssueStatusState.Failed or ReportIssueStatusState.Unavailable ? Visibility.Visible : Visibility.Collapsed;
            _statusErrorText.Text = status == ReportIssueStatusState.Unavailable && _model.UnavailableKey is { } denied
                ? AppStrings.Get(denied, fallback: "Issue reporting isn't available to this profile.") : IssuesPageGate.ErrorText(_model.StatusError);
            _statusRetry.Visibility = status == ReportIssueStatusState.Failed ? Visibility.Visible : Visibility.Collapsed;
            _statusRetryText.Text = AppStrings.Get("common.tryAgain");
            PrimaryButtonText = AppStrings.Get(sending ? "web.issues.report.sending" : "web.issues.report.send");
            CloseButtonText = AppStrings.Get("common.cancel");
            IsPrimaryButtonEnabled = !_token.IsCancellationRequested && _model.CanSubmit;
        }
        else
        {
            _title.Text = AppStrings.Get("web.issues.report.sent.title");
            _sentDescription.Text = AppStrings.Get("web.issues.report.sent.description");
            PrimaryButtonText = AppStrings.Get("web.issues.report.sent.view");
            CloseButtonText = AppStrings.Get("common.done");
            IsPrimaryButtonEnabled = !_token.IsCancellationRequested && !sending && _model.IsCurrentOwner;
        }
        _syncing = false;
    }

    private void ShowSent()
    {
        // The form gives way to the thanks: a check before "Issue reported", then the description.
        _titleIcon.Content = WebUiIcon.Create("circle-check", 20, IssueUi.Resource("AccentBrush"));
        _titleIcon.Visibility = Visibility.Visible;
        _scroll.Content = _sent;
        Render();
        DispatcherQueue.TryEnqueue(() => { Reflow(); ScaleOnce(ref _scaledSent, _sent); });
    }

    /// <summary>
    /// Scales the dialog's own text once, after its controls have their templates: a second pass would scale text that
    /// already inherited the scaled size (the issue pages' Extra Large bug).
    /// </summary>
    private void ScaleOnce(ref bool done, params FrameworkElement[] roots)
    {
        if (done) return;
        done = true;
        foreach (var root in roots) _accessibility?.ApplySaved(root);
    }

    private static TextBlock Text(string text, double size, bool muted = false, Windows.UI.Text.FontWeight? weight = null, string? brush = null, bool wrap = true)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, LineHeight = size switch { 12 => 16, 13 => 18, 14 => 20, 18 => 24, _ => size * 1.4 },
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Foreground = IssueUi.Resource(brush ?? (muted ? "SecondaryTextBrush" : "PrimaryTextBrush")),
        };
        if (weight is { } value) block.FontWeight = value;
        return block;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}

/// <summary>A category pill: a button that says whether it is pressed, as the WebUI's aria-pressed toggle.</summary>
public sealed class PillButton : Button
{
    private bool _pressed;

    public bool Pressed
    {
        get => _pressed;
        set
        {
            if (_pressed == value) return;
            _pressed = value;
            (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(this) as PillAutomationPeer)?.RaiseToggled(!value, value);
        }
    }

    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new PillAutomationPeer(this);
}

internal sealed class PillAutomationPeer(PillButton owner) : Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(owner), Microsoft.UI.Xaml.Automation.Provider.IToggleProvider
{
    public ToggleState ToggleState => owner.Pressed ? ToggleState.On : ToggleState.Off;

    public void Toggle()
    {
        if (owner.IsEnabled) ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)this).Invoke();
    }

    protected override object GetPatternCore(Microsoft.UI.Xaml.Automation.Peers.PatternInterface patternInterface) =>
        patternInterface == Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle ? this : base.GetPatternCore(patternInterface);

    internal void RaiseToggled(bool before, bool after) => RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty,
        before ? ToggleState.On : ToggleState.Off, after ? ToggleState.On : ToggleState.Off);
}
