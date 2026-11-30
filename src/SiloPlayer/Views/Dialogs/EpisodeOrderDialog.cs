using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog : ContentDialog
{
    private const string Key = "web.item.episodeOrder.";
    private readonly string _seriesId;
    private readonly string _seriesTitle;
    private readonly Func<Task> _refreshSeries;
    private readonly Action _unsupported;
    private readonly SiloApiClient _client = App.Services.GetRequiredService<SiloApiClient>();
    private readonly EpisodeOrderApi _api = App.Services.GetRequiredService<EpisodeOrderApi>();
    private readonly EpisodeOrderActivity _activity = App.Services.GetRequiredService<EpisodeOrderActivity>();
    private readonly AuthService _auth = App.Services.GetRequiredService<AuthService>();
    private readonly ToastService _toast = App.Services.GetRequiredService<ToastService>();
    private readonly double _textScale = App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1;
    private readonly ApiIdentityContext _identity;
    private readonly long _access;
    private readonly long _session;
    private readonly string? _userId;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationTokenRegistration _navigation;
    private readonly Grid _root = new();
    private readonly Grid _heading = new();
    private readonly Grid _editor = new();
    private readonly Grid _workspace = new();
    private readonly Grid _body = new();
    private readonly Grid _footer = new() { ColumnSpacing = 12, RowSpacing = 6 };
    private readonly StackPanel _confirmation = new() { Spacing = 12, Visibility = Visibility.Collapsed };
    private readonly Border _notice = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly Button _corner;
    private readonly TextBlock _history;
    private readonly TextBlock _unplaced;
    private readonly ProgressRing _savingRing = new() { Width = 15, Height = 15, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0),
        Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _scroll;
    private EpisodeOrderEditorState? _state;
    private CancellationTokenSource? _fitsRead;
    private EpisodeOrderChoice? _askedForFits;
    private readonly Dictionary<EpisodeOrderChoice, ApiResponse<AdminCustomSeasons>> _fitCache = [];
    private bool _readFailed, _fitsFailed, _saving, _allowClose, _narrow, _readingConflict;
    private DialogDecision? _decision;
    private bool _confirming => _decision != null;

    internal EpisodeOrderDialog(string seriesId, string seriesTitle, CancellationToken navigation,
        Func<Task> refreshSeries, Action unsupported)
    {
        _seriesId = seriesId;
        _seriesTitle = seriesTitle;
        _refreshSeries = refreshSeries;
        _unsupported = unsupported;
        _identity = _client.CaptureIdentityContext();
        _access = _client.CaptureContext().AccessGeneration;
        _session = _auth.SessionGeneration;
        _userId = _auth.CurrentUser?.Id;
        _navigation = navigation.Register(() => DispatcherQueue.TryEnqueue(ForceClose));

        _title = Text("", 15, bold: true);
        _subtitle = Text(seriesTitle, 12, muted: true);
        _corner = EditorDialogPresentation.CornerClose(this);
        _heading.Padding = new Thickness(20, 14, 54, 12);
        AutomationProperties.SetAutomationId(_heading, "episode-order-header");
        _heading.Children.Add(new StackPanel { Spacing = 3, Children = { _title, _subtitle } });
        Title = _heading;
        AutomationProperties.SetHelpText(this, T("description"));
        EditorDialogPresentation.Configure(this, 1760, new Thickness(0));
        Resources["ContentDialogTitleMargin"] = new Thickness(0);
        Transitions = new TransitionCollection();
        DefaultButton = ContentDialogButton.Primary;

        _root.Children.Add(_editor);
        _root.Children.Add(_confirmation);
        _root.Children.Add(_dragLayer);
        AutomationProperties.SetAutomationId(_confirmation, "episode-order-confirmation");
        _editor.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _editor.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _editor.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        AutomationProperties.SetAutomationId(_body, "episode-order-body");
        _notice.Margin = new Thickness(0, 0, 0, 16);
        AutomationProperties.SetAutomationId(_notice, "episode-order-notice");
        _body.Children.Add(_notice);
        Grid.SetRow(_workspace, 1);
        _body.Children.Add(_workspace);
        _scroll = Scroll(_body);
        AutomationProperties.SetAutomationId(_scroll, "episode-order-body-scroll");
        _history = Text(T("footer"), 12, muted: true);
        _unplaced = Text("", 12, bold: true);
        _unplaced.Foreground = Brush("WarningBrush");
        _footer.Padding = new Thickness(20, 12, 20, 0);
        _footer.Children.Add(IconText("history", _history));
        _footer.Children.Add(_unplaced);
        Grid.SetRow(_arrangerToolbar, 1);
        _editor.Children.Add(_arrangerToolbar);
        Grid.SetRow(_footer, 2);
        _editor.Children.Add(_footer);
        Content = _root;
        InitializePickers();
        RegisterArrangerPointerMode();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape && _arrangeView?.CancelDrag() == true)
                args.Handled = true;
        };

        AppLocalization.Register(this, Render);
        _root.Loaded += (_, _) => PrepareTemplate();
        PrimaryButtonClick += (sender, args) =>
        {
            if (_decision is { } decision)
            {
                if (decision.Confirmed == null) { _allowClose = true; return; }
                args.Cancel = true;
                _decision = null;
                Render();
                DispatcherQueue.TryEnqueue(() => decision.Confirmed());
                return;
            }
            args.Cancel = true;
            DispatcherQueue.TryEnqueue(() => _ = RequestSaveAsync());
        };
        CloseButtonClick += (sender, args) =>
        {
            if (!_confirming) return;
            args.Cancel = true;
            CancelDecision();
        };
        Closing += (_, args) =>
        {
            if (_allowClose) return;
            if (_arrangeView?.CancelDrag() == true) { args.Cancel = true; return; }
            if (_saving) { args.Cancel = true; return; }
            if (_confirming)
            {
                args.Cancel = true;
                CancelDecision();
            }
            else if (ArrangementEdited || _state?.Changed == true)
            {
                args.Cancel = true;
                ConfirmDiscard(ArrangementEdited ? A("discardBody") : T("discardBody"));
            }
        };
        Opened += async (_, _) =>
        {
            if (XamlRoot is { } root) root.Changed += RootChanged;
            _client.ContextInvalidated += OnContextInvalidated;
            _auth.ProfileChanged += OnContextInvalidated;
            _auth.UserChanged += OnContextInvalidated;
            _auth.LoggedOut += OnContextInvalidated;
            Render();
            PrepareTemplate();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PrepareTemplate);
            await LoadAsync();
        };
        Closed += (_, _) =>
        {
            _arrangeView?.CancelDrag();
            _lifetime.Cancel();
            _navigation.Dispose();
            _client.ContextInvalidated -= OnContextInvalidated;
            _auth.ProfileChanged -= OnContextInvalidated;
            _auth.UserChanged -= OnContextInvalidated;
            _auth.LoggedOut -= OnContextInvalidated;
            if (XamlRoot is { } root) root.Changed -= RootChanged;
        };
        Render();
    }

    private bool Current => _client.IsCurrentIdentityContext(_identity)
        && _client.CaptureContext().AccessGeneration == _access && AuthorizationPolicy.CanCurateMetadata(_auth)
        && _auth.SessionGeneration == _session && _auth.CurrentUser?.Id == _userId;
    private bool Open => !_lifetime.IsCancellationRequested;

    private void OnContextInvalidated()
    {
        if (!Current) DispatcherQueue.TryEnqueue(ForceClose);
    }

    private void ForceClose()
    {
        if (!Open) return;
        _allowClose = true;
        Hide();
    }

    private async Task LoadAsync()
    {
        if (!Current || !Open) { ForceClose(); return; }
        try
        {
            var read = await _api.GetEpisodeOrderAsync(_client.CaptureContext(), _seriesId, true, _lifetime.Token);
            if (!Current || !Open) return;
            if (read == null) { _unsupported(); ForceClose(); return; }
            _state = new(read);
            Render();
            QueueFits();
            QueueArrangement();
        }
        catch (Exception) when (!Open || !Current) { }
        catch (Exception)
        {
            _readFailed = true;
            Render();
        }
    }

    private void Edit(Action<EpisodeOrderEditorState> edit)
    {
        if (_state == null || _saving || !Open || !Current) return;
        var previous = _state;
        var proposed = previous.Copy();
        edit(proposed);
        BeforeSwitchToCustom(previous, proposed);
        var changedBasis = previous.FitBasis != proposed.FitBasis;
        void Commit()
        {
            if (!Open || !Current) return;
            if (changedBasis)
            {
                _reopenStoredFrom = null;
                _arrangementBasis = null;
            }
            _state = proposed;
            QueueFits();
            QueueArrangement();
            Render();
        }
        if (changedBasis && ArrangementEdited) ConfirmDiscard(A("startOverBody"), Commit);
        else Commit();
    }

    private void QueueFits()
    {
        if (!Open || !Current || _state == null || _state.FitBasis == _askedForFits) return;
        _askedForFits = _state.FitBasis;
        _fitsRead?.Cancel();
        _fitsRead = null;
        _fitsFailed = false;
        if (_fitCache.TryGetValue(_askedForFits, out var cached))
        {
            _state.AcceptFits(_askedForFits, cached.Body);
            Render();
            QueueFits();
            return;
        }
        _ = LoadFitsAsync(_askedForFits);
    }

    private async Task LoadFitsAsync(EpisodeOrderChoice basis)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _fitsRead = read;
        Render();
        try
        {
            var data = await _api.GetCustomSeasonsAsync(_client.CaptureContext(), _seriesId, basis, read.Token);
            if (!Current || read.IsCancellationRequested || basis != _state?.FitBasis) return;
            _fitsFailed = data == null;
            if (data != null)
            {
                _fitCache[basis] = data;
                _state.AcceptFits(basis, data.Body);
            }
        }
        catch (Exception) when (read.IsCancellationRequested || !Current) { }
        catch (Exception) { _fitsFailed = true; }
        finally
        {
            if (ReferenceEquals(_fitsRead, read))
            {
                _fitsRead = null;
                if (Open && Current)
                {
                    QueueFits();
                    QueueArrangement();
                    Render();
                }
            }
        }
    }

    private async Task ApplyAsync()
    {
        if (!Open || !Current || _saving || _readingConflict || _state is not { } state) return;
        var arrangement = CustomLayout ? _arrangement : null;
        if (CustomLayout ? ArrangementBusy || arrangement?.CanSave != true : !state.CanApply) return;
        if (!_activity.TryStart(_identity, _seriesId)) return;
        var owner = _client.CaptureContext();
        _saving = true;
        if (arrangement != null) arrangement.BeginSave();
        else state.BeginSave();
        Render();
        using var budget = new CancellationTokenSource(MaintenanceJobFollower.DefaultMaxWait);
        Action<string?, ToastContainer.ToastKind>? finishToast = null;
        var accepted = false;
        var orderChanged = false;
        void Accepted()
        {
            if (!Current || accepted) return;
            accepted = true;
            finishToast = _toast.StartProgress(T("applying", ("title", _seriesTitle)), T("appliedBody"), () => Current);
            ForceClose();
        }
        void Retire()
        {
            if (Current) return;
            budget.Cancel();
            DispatcherQueue.TryEnqueue(() => finishToast?.Invoke(null, ToastContainer.ToastKind.Progress));
        }
        _client.ContextInvalidated += Retire;
        _auth.ProfileChanged += Retire;
        _auth.UserChanged += Retire;
        _auth.LoggedOut += Retire;
        try
        {
            void OnSaved(EpisodeOrderJobReceipt _) => DispatcherQueue.TryEnqueue(Accepted);
            var result = arrangement != null
                ? await _api.SaveCustomSeasonsAndWaitAsync(owner, _seriesId, arrangement.ETag!, arrangement.BuildSave(), OnSaved, budget.Token)
                : await _api.SaveEpisodeOrderAndWaitAsync(owner, _seriesId, state.ETag!, state.Choice, OnSaved, budget.Token);
            if (!Current) return;
            orderChanged = result.Outcome is EpisodeOrderSaveOutcome.Applied or EpisodeOrderSaveOutcome.RenumberFailed
                or EpisodeOrderSaveOutcome.RenumberUnconfirmed or EpisodeOrderSaveOutcome.SavedNotApplied;
            if (result.Outcome is EpisodeOrderSaveOutcome.Applied or EpisodeOrderSaveOutcome.RenumberFailed
                or EpisodeOrderSaveOutcome.RenumberUnconfirmed)
            {
                Accepted();
                var applied = result.Outcome == EpisodeOrderSaveOutcome.Applied;
                finishToast?.Invoke(T(applied ? "appliedDone" : "applyFailed", ("title", _seriesTitle)),
                    applied ? ToastContainer.ToastKind.Success : ToastContainer.ToastKind.Error);
                finishToast = null;
                PublishRenumbering();
                return;
            }
            if (!Open) return;
            if (result.Outcome == EpisodeOrderSaveOutcome.NotSupported) { _unsupported(); ForceClose(); return; }
            if (arrangement != null) arrangement.ObserveSave(result);
            else state.ObserveSave(result);
            if (result.Outcome == EpisodeOrderSaveOutcome.Conflict)
            {
                orderChanged = true;
                if (arrangement == null) await ReadConflictAsync(state);
            }
            else if (EpisodeOrderEditorState.FailureKey(result.Outcome) is { } failure)
                _toast.Error(AppStrings.Get(failure));
        }
        catch (OperationCanceledException) when (!Current) { }
        catch (Exception) { if (Current && Open) _toast.Error(T("saveFailed")); }
        finally
        {
            _client.ContextInvalidated -= Retire;
            _auth.ProfileChanged -= Retire;
            _auth.UserChanged -= Retire;
            _auth.LoggedOut -= Retire;
            finishToast?.Invoke(null, ToastContainer.ToastKind.Progress);
            _activity.Finish(_identity, _seriesId, orderChanged && Current);
            _saving = false;
            if (Open && Current)
            {
                Render();
                QueueFits();
            }
        }
    }

    private async Task ReadConflictAsync(EpisodeOrderEditorState state)
    {
        _readingConflict = true;
        Render();
        try
        {
            var latest = await _api.GetEpisodeOrderAsync(_client.CaptureContext(), _seriesId, true, _lifetime.Token);
            if (Open && Current && latest != null) state.ObserveConflictOrder(latest);
        }
        catch (Exception) { /* The 412 already supplied the current validator. */ }
        finally { _readingConflict = false; }
    }

    private void PublishRenumbering()
    {
        var context = _client.CaptureContext();
        WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.ItemMetadataRefreshed,
            _seriesId, _seriesId, context: context));
        App.Services.GetService<DetailMetadataChangeHub>()?.NotifyItemChanged(_seriesId, structural: true);
    }

    private void Render()
    {
        _narrow = (XamlRoot?.Size.Width ?? 1100) < 680;
        _title.Text = _decision?.Title ?? T("title");
        AutomationProperties.SetHelpText(this, _decision?.Body ?? T("description"));
        _subtitle.Visibility = _confirming ? Visibility.Collapsed : Visibility.Visible;
        PrimaryButtonText = _decision?.Accept ?? (CustomLayout ? A("save") : T("apply"));
        CloseButtonText = _decision?.Cancel ?? AppStrings.Get("common.cancel");
        var defaultButton = _confirming ? ContentDialogButton.Close : ContentDialogButton.Primary;
        if (DefaultButton != defaultButton) DefaultButton = defaultButton;
        IsPrimaryButtonEnabled = _confirming || !_saving && !_readingConflict && _state?.CanApply == true;
        IsSecondaryButtonEnabled = false;
        _corner.IsEnabled = !_saving;
        _editor.Visibility = _confirming ? Visibility.Collapsed : Visibility.Visible;
        _confirmation.Visibility = _confirming ? Visibility.Visible : Visibility.Collapsed;
        _confirmation.Padding = new Thickness(20, 10, 20, 12);
        _confirmation.Children.Clear();
        if (_decision != null) _confirmation.Children.Add(Text(_decision.Body, 14, muted: true));
        _history.Text = CustomLayout ? A("footer") : T("footer");
        _unplaced.Text = !CustomLayout && _state is { Unplaced: > 0 } state ? T("unplacedShort", ("count", state.Unplaced)) : "";
        _unplaced.Visibility = _unplaced.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RenderNotice();
        RenderPickers();
        RenderArrangementCommands();
        Reflow();
    }

    private void RenderNotice()
    {
        var notice = CustomLayout ? (ArrangementBusy ? null : _arrangement?.Notice) : _state?.Notice;
        _notice.Visibility = notice == null ? Visibility.Collapsed : Visibility.Visible;
        if (notice == null) return;
        _notice.CornerRadius = new CornerRadius(12);
        _notice.Padding = new Thickness(14);
        _notice.BorderThickness = new Thickness(1);
        _notice.BorderBrush = Tinted("WarningBrush", .45);
        _notice.Background = Tinted("WarningBrush", .12);
        var saved = notice == EpisodeOrderSaveOutcome.SavedNotApplied;
        var message = saved ? T("savedNotApplied") : CustomLayout ? A("conflictInline") : _state!.HasConflictOrder
            ? T("conflictInlineNow", ("order", EpisodeOrderText.EpisodeOrderSummary(_state.Saved))) : T("conflictInline");
        var label = Text(message, 13, bold: true);
        AutomationProperties.SetLiveSetting(label, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var row = IconText("warning", label, "WarningBrush");
        if (!saved) { _notice.Child = row; return; }
        var refresh = Command(T("refreshSeries"), "episode-order-refresh", "AccentButtonStyle");
        refresh.Click += async (_, _) =>
        {
            if (!Open || !Current || _saving || _allowClose) return;
            ForceClose();
            try { await _refreshSeries(); }
            catch (Exception) { if (Current) _toast.Error(AppStrings.Get("web.item.toast.refreshFailed")); }
        };
        var layout = new Grid { RowSpacing = 10, ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (_narrow)
        {
            layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(refresh, 1);
        }
        else
        {
            layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(refresh, 1);
        }
        layout.Children.Add(row);
        layout.Children.Add(refresh);
        _notice.Child = layout;
    }

    private void RootChanged(XamlRoot root, XamlRootChangedEventArgs args)
    {
        var narrow = root.Size.Width < 680;
        if (narrow != _narrow) Render();
        else
        {
            SetPickerGrid();
            Reflow();
        }
    }

    private void PrepareTemplate()
    {
        if (!Open) return;
        EditorDialogPresentation.PlaceCornerClose(this, _heading, _corner);
        Reflow();
    }

    private void Reflow()
    {
        var size = XamlRoot?.Size ?? new Windows.Foundation.Size(1100, 840);
        _narrow = size.Width < 680;
        MountBody();
        var width = _confirming ? Math.Min(460, size.Width) : Math.Min(1760, size.Width - (_narrow ? 0 : 48));
        _root.Width = _heading.Width = Math.Max(160, width - 2);
        CornerRadius = new CornerRadius(_narrow && !_confirming ? 0 : 12);
        _footer.ColumnDefinitions.Clear();
        _footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _footer.RowDefinitions.Clear();
        _footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(_unplaced, _narrow ? 0 : 1);
        Grid.SetRow(_unplaced, _narrow ? 1 : 0);
        _unplaced.HorizontalAlignment = HorizontalAlignment.Right;

        EditorDialogPresentation.ReflowCommands(this, _narrow, new Thickness(20, 12, 20, 14), buttonHeight: 36);
        if (EditorDialogPresentation.Descendants<Border>(this).FirstOrDefault(border => border.Name == "BackgroundElement") is { } surface)
            surface.MaxHeight = Math.Max(160, size.Height - (_narrow && !_confirming ? 0 : 48));
        _heading.Measure(new Windows.Foundation.Size(_heading.Width, double.PositiveInfinity));
        var commands = EditorDialogPresentation.Descendants<Grid>(this).FirstOrDefault(grid => grid.Name == "CommandSpace");
        if (commands?.Children.OfType<Button>().FirstOrDefault(button => button.Name == "PrimaryButton") is { } primary)
        {
            if (_confirming)
            {
                primary.Style = (Style)Application.Current.Resources["DestructiveButtonStyle"];
                primary.Background = Brush("DestructiveFillBrush");
                primary.Foreground = Brush("DestructiveForegroundBrush");
            }
            if (!commands.Children.Contains(_savingRing)) commands.Children.Add(_savingRing);
            Grid.SetColumn(_savingRing, Grid.GetColumn(primary));
            Grid.SetRow(_savingRing, Grid.GetRow(primary));
            _savingRing.IsActive = _saving;
            _savingRing.Visibility = _saving ? Visibility.Visible : Visibility.Collapsed;
            if (_saving) primary.Padding = new Thickness(30, 4, 12, 4);
            if (commands.Children.OfType<Button>().FirstOrDefault(button => button.Name == "CloseButton") is { } cancel)
                cancel.IsEnabled = !_saving;
        }
        commands?.Measure(new Windows.Foundation.Size(_root.Width, double.PositiveInfinity));
        var height = _narrow ? size.Height : Math.Min(1080, size.Height - 48);
        _root.Height = _confirming ? double.NaN : Math.Max(80, height - _heading.DesiredSize.Height
            - (commands?.DesiredSize.Height ?? 62) - 2);
    }

    private void MountBody()
    {
        // The wide body is a finite grid. Auto rows keep the chrome visible and
        // the star row gives up height to notices and the selection toolbar.
        if (_narrow && !_editor.Children.Contains(_scroll))
        {
            _editor.Children.Remove(_body);
            _body.Padding = new Thickness(0);
            _scroll.Padding = new Thickness(20, 14, 34, 16);
            _scroll.Content = _body;
            _editor.Children.Insert(0, _scroll);
        }
        else if (!_narrow && !_editor.Children.Contains(_body))
        {
            _editor.Children.Remove(_scroll);
            _scroll.Content = null;
            _body.Padding = new Thickness(20, 14, 27, 16);
            _editor.Children.Insert(0, _body);
        }
    }

    private string? FocusedChoice(FrameworkElement choices)
    {
        if (choices.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not RadioButton focused
            || !EditorDialogPresentation.Descendants<RadioButton>(choices).Contains(focused)) return null;
        return AutomationProperties.GetAutomationId(focused);
    }

    private void RestoreChoiceFocus(FrameworkElement choices, string? focused)
    {
        if (focused == null) return;
        if (EditorDialogPresentation.Descendants<RadioButton>(choices).FirstOrDefault(radio =>
                radio.IsEnabled && AutomationProperties.GetAutomationId(radio) == focused) is { } target)
            DispatcherQueue.TryEnqueue(() => { if (target.IsLoaded) target.Focus(FocusState.Keyboard); });
    }

    private static string T(string key, params (string Name, object Value)[] args)
        => AppStrings.Get(Key + key, args.ToDictionary(arg => arg.Name, arg => (object?)arg.Value));

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static Brush Tinted(string key, double opacity) => new SolidColorBrush(((SolidColorBrush)Brush(key)).Color) { Opacity = opacity };

    private TextBlock Text(string text, double size, bool muted = false, bool bold = false) => new()
    {
        Text = text, FontSize = size * _textScale, TextWrapping = TextWrapping.Wrap,
        Foreground = Brush(muted ? "SecondaryTextBrush" : "PrimaryTextBrush"),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
    };

    private Button Command(string text, string id, string style = "GhostButtonStyle")
    {
        var label = Text(text, 13, bold: true);
        if (style == "AccentButtonStyle") label.Foreground = Brush("AccentForegroundBrush");
        var button = new Button { Content = label, Padding = new Thickness(10, 6, 10, 6),
            Style = (Style)Application.Current.Resources[style] };
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, text);
        return button;
    }

    private static ScrollViewer Scroll(FrameworkElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };

    private static Grid IconText(string icon, TextBlock text, string brush = "SecondaryTextBrush")
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        FrameworkElement graphic = icon switch
        {
            "history" => WebUiIcon.Navigation(icon, 14, Brush(brush)),
            "warning" => new Border
            {
                Width = 28, Height = 28, CornerRadius = new CornerRadius(7), Background = Tinted(brush, .15),
                Child = new FontIcon { Glyph = "\uE7BA", FontSize = 14, Foreground = Brush(brush) },
            },
            _ => WebUiIcon.Create(icon, 14, Brush(brush)),
        };
        graphic.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(graphic);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return row;
    }
}
